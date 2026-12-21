using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.CodeAnalysis.Text;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.ComponentModelHost;
using Microsoft.VisualStudio.LanguageServices;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Text.Tagging;
using Microsoft.VisualStudio.Threading;
using Pomp.Tools;
using Pomp.Ui;
using Pomp.VisualStudio.Adapters;
using Pomp.VisualStudio.Composition;
using static Pomp.Hosting.PompLanguage;
using Task = System.Threading.Tasks.Task;

namespace Pomp.VisualStudio.Editor
{
    /// <summary>One immutable text and project context per lookup. No navigation or editor mutation during discovery.</summary>
    internal static partial class ScopeDeclarations
    {
        private enum Mode { Automatic, Current, Outline }

        internal static async Task<IReadOnlyList<ScopeItem>> FindAsync(IWpfTextView view, IComponentModel components, JoinableTaskFactory jtf, bool outline, CancellationToken token,
            Action? incomplete = null, ScopeItem? automatic = null)
        {
            await jtf.SwitchToMainThreadAsync(token);
            if (view.IsClosed || !components.GetService<ITextDocumentFactoryService>().TryGetTextDocument(view.TextBuffer, out var document)) return Array.Empty<ScopeItem>();
            var snapshot = view.TextSnapshot;
            var caret = view.Caret.Position.BufferPosition;
            if (caret.Snapshot != snapshot || !VsAdapterContext.IsFilePath(document.FilePath)) return Array.Empty<ScopeItem>();
            var file = new ComposerPrefillFile { FullPath = Path.GetFullPath(document.FilePath) };
            var selection = outline ? null : view.GetMultiSelectionBroker().AllSelections.Select(s => s.Extent.SnapshotSpan).ToArray();
            // A modal's inferred highlight is not an additional user selection. Still check it for changes after discovery.
            var inferred = selection is { Length: 1 } && automatic?.Target.Range is { } range &&
                VsAdapterContext.SamePath(automatic.Target.FullPath, file.FullPath) &&
                OffsetSpan(snapshot, range) == new TextSpan(selection[0].Start.Position, selection[0].Length);
            var items = await ReadAsync(file, snapshot, caret.Position, inferred ? null : selection, components, jtf, outline ? Mode.Outline : Mode.Current, token, incomplete: incomplete).ConfigureAwait(false);
            await jtf.SwitchToMainThreadAsync(token);
            if (view.IsClosed || view.TextSnapshot != snapshot || view.Caret.Position.BufferPosition != caret || !VsAdapterContext.SamePath(document.FilePath, file.FullPath)) return Array.Empty<ScopeItem>();
            if (selection != null && !selection.SequenceEqual(view.GetMultiSelectionBroker().AllSelections.Select(s => s.Extent.SnapshotSpan))) return Array.Empty<ScopeItem>();
            return items;
        }

        internal static Task<IReadOnlyList<ScopeItem>> FileAsync(ComposerPrefillFile file, IComponentModel components, JoinableTaskFactory jtf, CancellationToken token,
            EditorChatSelection? owner = null, Action? incomplete = null, Action<ITextSnapshot?, DateTime?>? observed = null) =>
            ReadAsync(file, null, null, null, components, jtf, Mode.Outline, token, owner: owner, incomplete: incomplete, observed: observed);

        internal static async Task<IReadOnlyList<WorkRange>?> ResolveSymbolsAsync(string root, IReadOnlyList<ComposerPrefillFile> targets, string text,
            IComponentModel components, JoinableTaskFactory jtf, CancellationToken token)
        {
            if (targets.Count == 0) return Array.Empty<WorkRange>();
            var first = targets[0];
            foreach (var target in targets)
            {
                token.ThrowIfCancellationRequested();
                if (target.Kind != "symbol" || target.Range is not { SymbolId: not null, SymbolKind: not null, Fingerprint: not null } ||
                    !string.Equals(target.FullPath, first.FullPath, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(target.ProjectPath, first.ProjectPath, StringComparison.OrdinalIgnoreCase)) return null;
            }
            var items = await ReadAsync(first, null, null, null, components, jtf, Mode.Outline, token, (root, targets, text)).ConfigureAwait(false);
            return items.Count == targets.Count ? items.Select(item => item.Target.Range!).ToArray() : null;
        }

        private static async Task<IReadOnlyList<ScopeItem>> ReadAsync(ComposerPrefillFile requested, ITextSnapshot? snapshot, int? position,
            SnapshotSpan[]? selection, IComponentModel components, JoinableTaskFactory jtf, Mode mode, CancellationToken token,
            (string Root, IReadOnlyList<ComposerPrefillFile> Targets, string Text)? batch = null, EditorChatSelection? owner = null,
            Action? incomplete = null, Action<ITextSnapshot?, DateTime?>? observed = null)
        {
            token.ThrowIfCancellationRequested();
            await jtf.SwitchToMainThreadAsync(token);
            var services = PompServices.Current;
            if (services == null || !VsAdapterContext.IsFilePath(requested.FullPath)) return Array.Empty<ScopeItem>();
            // A queued request already carries its originating session's authorized snapshot. Never read it via the active tab.
            var chat = batch.HasValue ? default : owner ?? new EditorChatSelection(services.ActiveSession);
            var context = new VsAdapterContext(services.Package, jtf, services.Logger);
            var guard = new PathGuard(batch?.Root ?? await context.GetWorkspaceRootAsync(token).ConfigureAwait(false));
            await TaskScheduler.Default;
            if (!guard.TryResolve(requested.FullPath, out var path, out _) || (requested.ProjectPath != null && !guard.TryResolve(requested.ProjectPath, out _, out _)))
            {
                incomplete?.Invoke();
                return Array.Empty<ScopeItem>();
            }
            await jtf.SwitchToMainThreadAsync(token);
            if (!context.IsCurrentWorkspaceRoot(guard.Root) || (!batch.HasValue && !chat.IsSelected(services))) return Array.Empty<ScopeItem>();
            if (snapshot == null) snapshot = DocumentTable.TryGetTextBuffer(context, path)?.CurrentSnapshot;
            var workspace = components.GetService<VisualStudioWorkspace>();
            var kinds = batch.HasValue ? new HashSet<string>(batch.Value.Targets.Select(t => t.Range!.SymbolKind!), StringComparer.Ordinal) : null;
            var projectFilter = requested.ProjectPath;
            var document = workspace == null ? null : RoslynDocument(workspace, path, projectFilter);
            var project = requested.ProjectPath ?? document?.Project.FilePath;
            EnvDTE.ProjectItem? item = null;
            if (document?.SupportsSyntaxTree != true || !document.SupportsSemanticModel || project == null || Wants(kinds, "codeModel."))
            {
                var ambiguous = project == null && document == null && workspace?.CurrentSolution.GetDocumentIdsWithFilePath(path).Length > 1;
                item = ProjectItem(context, path, project, openOnly: ambiguous);
                if (ambiguous && item == null) { incomplete?.Invoke(); return Array.Empty<ScopeItem>(); }
                if (project == null && item != null)
                {
                    try { project = item.ContainingProject?.FullName; }
                    catch (Exception ex) when (ProviderError(ex)) { }
                    if (document == null && project != null && workspace != null)
                    {
                        projectFilter = project;
                        document = RoslynDocument(workspace, path, projectFilter);
                    }
                }
            }
            await TaskScheduler.Default;
            token.ThrowIfCancellationRequested();
            if (!VsAdapterContext.IsFilePath(project) || !guard.TryResolve(project, out _, out _) || !File.Exists(project)) project = null;
            if (requested.ProjectPath != null && (project == null || (document == null && item == null))) return Array.Empty<ScopeItem>();
            if (batch.HasValue && !string.Equals(project, requested.ProjectPath, StringComparison.OrdinalIgnoreCase)) return Array.Empty<ScopeItem>();
            var file = FileTarget(guard, path, project);
            SourceText source;
            DateTime? modified = null;
            if (position.HasValue)
            {
                chat.Session.RequireEditorRead(path, guard.Root);
                source = SourceText.From(snapshot!.GetText());
            }
            else
            {
                if (snapshot == null)
                {
                    var info = new FileInfo(path);
                    if (!info.Exists || (document == null && info.Length > 2000000)) { incomplete?.Invoke(); return Array.Empty<ScopeItem>(); }
                    modified = info.LastWriteTimeUtc;
                }
                var text = batch?.Text ?? await chat.Session.ReadWorkTargetBufferAsync(guard.Root, path, token).ConfigureAwait(false);
                if (text.IndexOf('\0') >= 0) return Array.Empty<ScopeItem>();
                if (snapshot != null && !SameText(snapshot, text, token)) { incomplete?.Invoke(); return Array.Empty<ScopeItem>(); }
                source = SourceText.From(text);
            }

            var entries = await DiscoverAsync(context, components, document, item, snapshot, source, path, project, position, mode, kinds, token, incomplete).ConfigureAwait(false);
            await TaskScheduler.Default;
            token.ThrowIfCancellationRequested();
            var identities = new SymbolIds();
            foreach (var entry in entries)
            {
                token.ThrowIfCancellationRequested();
                if (!entry.Range && entry.Symbol != null) entry.Identity = identities.Get(entry.Symbol, token);
            }
            IReadOnlyList<ScopeItem> result;
            if (batch.HasValue) result = Rebind(file, source, entries, batch.Value.Targets, token);
            else if (mode == Mode.Automatic)
            {
                var member = Innermost(source, entries, position!.Value, membersOnly: true);
                if (member == null) return Array.Empty<ScopeItem>();
                result = new[] { ToItem(file, source, member, source.ToString()) };
            }
            else if (mode == Mode.Outline) result = Outline(file, source, entries, position, token);
            else result = await CurrentAsync(chat, guard, file, source, snapshot!, selection, position!.Value, entries, document, identities, token, incomplete).ConfigureAwait(false);
            if (modified.HasValue && File.GetLastWriteTimeUtc(path) != modified.Value) { incomplete?.Invoke(); return Array.Empty<ScopeItem>(); }
            await jtf.SwitchToMainThreadAsync(token);
            if (services != PompServices.Current || !context.IsCurrentWorkspaceRoot(guard.Root) || (!batch.HasValue && !chat.IsSelected(services)) ||
                (position == null && DocumentTable.TryGetTextBuffer(context, path)?.CurrentSnapshot != snapshot)) return Array.Empty<ScopeItem>();
            if (document != null && workspace != null && RoslynDocument(workspace, path, projectFilter)?.Id != document.Id) return Array.Empty<ScopeItem>();
            token.ThrowIfCancellationRequested();
            observed?.Invoke(snapshot, modified);
            return result;
        }

        internal static bool SameText(ITextSnapshot snapshot, string text, CancellationToken token)
        {
            if (snapshot.Length != text.Length) return false;
            var block = new char[Math.Min(text.Length, 4096)];
            for (var start = 0; start < text.Length; start += block.Length)
            {
                token.ThrowIfCancellationRequested();
                var count = Math.Min(block.Length, text.Length - start);
                snapshot.CopyTo(start, block, 0, count);
                for (var i = 0; i < count; i++) if (block[i] != text[start + i]) return false;
            }
            return true;
        }

        internal static async Task<(Span Span, ScopeItem Item)?> MemberAsync(ITextSnapshot snapshot, string path, int position, IComponentModel components, JoinableTaskFactory jtf, CancellationToken token)
        {
            if (!VsAdapterContext.IsFilePath(path)) return null;
            var items = await ReadAsync(new ComposerPrefillFile { FullPath = path }, snapshot, position, null, components, jtf, Mode.Automatic, token).ConfigureAwait(false);
            if (items.Count == 0) return null;
            var range = items[0].Target.Range!;
            var start = snapshot.GetLineFromLineNumber(range.StartLine).Start.Position + range.StartColumn;
            var end = snapshot.GetLineFromLineNumber(range.EndLine).Start.Position + range.EndColumn;
            return (Span.FromBounds(start, end), items[0]);
        }

        private static IReadOnlyList<ScopeItem> Rebind(ComposerPrefillFile file, SourceText source, List<Entry> entries,
            IReadOnlyList<ComposerPrefillFile> targets, CancellationToken token)
        {
            // The old location is not evidence of identity: another owner can now contain the exact same text there.
            var wanted = new HashSet<string>(targets.Select(t => t.Range!.SymbolId!), StringComparer.Ordinal);
            var matches = new Dictionary<(string Id, string Fingerprint), ScopeItem?>();
            var text = source.ToString();
            foreach (var entry in entries)
            {
                token.ThrowIfCancellationRequested();
                if (entry.Range) continue;
                var id = entry.Identity;
                if (id == null || !wanted.Contains(id)) continue;
                var candidate = ToItem(file, source, entry, text);
                var key = (id, candidate.Target.Range!.Fingerprint!);
                if (!matches.TryGetValue(key, out var prior)) matches.Add(key, candidate);
                else if (prior != null && prior.Key != candidate.Key) matches[key] = null;
            }
            var result = new ScopeItem[targets.Count];
            for (var i = 0; i < result.Length; i++)
            {
                var original = targets[i].Range!;
                if (!matches.TryGetValue((original.SymbolId!, original.Fingerprint!), out var item) ||
                    item == null || item.Target.Range!.SymbolKind != original.SymbolKind) return Array.Empty<ScopeItem>();
                result[i] = item;
            }
            return result;
        }

        /// <summary>Never pick the first of a set of linked files. The open text container identifies the active project.</summary>
        internal static Document? RoslynDocument(Workspace workspace, string path, string? projectPath)
        {
            var solution = workspace.CurrentSolution;
            Document? only = null;
            var ambiguous = false;
            foreach (var id in solution.GetDocumentIdsWithFilePath(path))
            {
                var document = solution.GetDocument(id);
                if (document == null || (projectPath != null && !VsAdapterContext.SamePath(projectPath, document.Project.FilePath))) continue;
                if (workspace.IsDocumentOpen(id) && document.TryGetText(out var text) && workspace.GetDocumentIdInCurrentContext(text.Container) == id) return document;
                if (only != null) ambiguous = true;
                only = document;
            }
            return ambiguous ? null : only;
        }

        internal static bool ProviderError(Exception ex) => ex is COMException || ex is InvalidOperationException || ex is NotSupportedException ||
            ex is NotImplementedException || ex is ArgumentException || ex is InvalidCastException || ex is IOException || ex is TimeoutException;

        private static bool Wants(HashSet<string>? kinds, string prefix) => kinds != null && kinds.Any(k => k.StartsWith(prefix, StringComparison.Ordinal));

        /// <summary>Null means unavailable. A successful, empty language-service result is authoritative.
        /// Rebinding only queries the original providers and never upgrades a fold to a symbol.</summary>
        private static async Task<List<Entry>> DiscoverAsync(VsAdapterContext context, IComponentModel components, Document? document,
            EnvDTE.ProjectItem? item, ITextSnapshot? snapshot, SourceText source, string path, string? project, int? position, Mode mode,
            HashSet<string>? kinds, CancellationToken token, Action? incomplete)
        {
            token.ThrowIfCancellationRequested();
            List<Entry>? entries = null;
            List<Entry>? semantic = null;
            var supplementRoot = true;
            var native = Wants(kinds, "codeModel.");
            var scanner = Wants(kinds, "scanner.");
            var budget = mode == Mode.Automatic ? 950 : 5000;
            if (document?.SupportsSyntaxTree == true && document.SupportsSemanticModel && (kinds == null || Wants(kinds, "roslyn.")))
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
                limit.CancelAfter(budget);
                var collected = new List<Entry>();
                try
                {
                    semantic = await RoslynAsync(document, source, position, mode, kinds, collected, limit.Token, incomplete).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested && limit.IsCancellationRequested) { incomplete?.Invoke(); }
                catch (Exception ex) when (ProviderError(ex))
                {
                    if (!ScopeRelations.Unavailable(ex)) incomplete?.Invoke();
                    context.LogUnexpected("Reading language service declarations", ex);
                }
                if (semantic == null && collected.Count > 0 && kinds == null)
                {
                    incomplete?.Invoke();
                    semantic = collected;
                }
                if (semantic != null && !native && !scanner) return semantic;
            }
            token.ThrowIfCancellationRequested();
            if (native || scanner || kinds == null)
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
                limit.CancelAfter(budget);
                try
                {
                    // A Roslyn document can expose syntax but no usable semantic service. Only
                    // resolve the apartment-bound project item once Roslyn has actually declined.
                    if (item == null && document?.SupportsSyntaxTree == true && document.SupportsSemanticModel && project != null)
                    {
                        await context.Jtf.SwitchToMainThreadAsync(limit.Token);
                        item = ProjectItem(context, path, project);
                    }
                    if (item != null)
                    {
                        entries = new List<Entry>();
                        var root = await CodeModelAsync(context.Jtf, item, source, path, position, mode, entries, limit.Token).ConfigureAwait(false);
                        if (root.HasValue)
                        {
                            supplementRoot = root.Value;
                            if (supplementRoot || entries.Any(e => e.Incomplete)) incomplete?.Invoke();
                        }
                    }
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested && limit.IsCancellationRequested)
                {
                    if (kinds != null) return new List<Entry>();
                    incomplete?.Invoke();
                }
                catch (Exception ex) when (ProviderError(ex))
                {
                    if (!ScopeRelations.Unavailable(ex)) incomplete?.Invoke();
                    context.LogUnexpected("Reading project declarations", ex);
                }
                await TaskScheduler.Default;
            }
            token.ThrowIfCancellationRequested();
            entries ??= new List<Entry>();
            var supplement = (kinds == null || scanner) && (supplementRoot || entries.Any(e => e.Incomplete));
            var structure = kinds == null && snapshot != null && (supplement || (mode != Mode.Automatic && entries.Count != 0));
            var blocks = !structure || mode == Mode.Automatic ? null : new List<(Span Span, string Category)>();
            IReadOnlyList<SourceDeclaration> tags = Array.Empty<SourceDeclaration>();
            if (structure)
            {
                await context.Jtf.SwitchToMainThreadAsync(token);
                try
                {
                    var factory = components.GetService<IBufferTagAggregatorFactoryService>();
                    if (factory != null) tags = EditorStructureDeclarations.Find(factory, snapshot!, token, blocks, incomplete);
                }
                catch (Exception ex) when (ProviderError(ex)) { incomplete?.Invoke(); context.LogUnexpected("Reading editor structure", ex); }
                await TaskScheduler.Default;
            }
            token.ThrowIfCancellationRequested();
            if (supplement)
            {
                var text = source.ToString();
                var covered = mode == Mode.Automatic && entries.Count == 0 && tags.Any(t => !t.IsType && Around(source, new TextSpan(t.Start, t.Length), position!.Value));
                var declarations = covered || source.Length > 500000 ? null :
                    await Task.Run(() => SourceDeclarations.Find(path, text), token).WithCancellation(token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (declarations == null && !covered && ((entries.Count == 0 && tags.Count == 0) ||
                    (source.Length > 500000 && SourceDeclarations.SupportsPath(path)))) incomplete?.Invoke();
                Supplement(entries, supplementRoot, tags, declarations, source, text, mode == Mode.Outline ? null : position, token);
            }
            if (blocks != null)
            {
                foreach (var block in blocks)
                {
                    var span = new TextSpan(block.Span.Start, block.Span.Length);
                    if (mode == Mode.Outline || Around(source, span, position!.Value))
                        entries.Add(new Entry(span, block.Category, block.Category) { Estimated = true, Range = true, Detail = Header(source, span) });
                }
            }
            if (semantic != null) entries.AddRange(semantic);
            return entries;
        }

        private static async Task<List<Entry>?> RoslynAsync(Document document, SourceText source, int? position, Mode mode, HashSet<string>? kinds,
            List<Entry> entries, CancellationToken token, Action? incomplete)
        {
            var original = await document.GetTextAsync(token).WithCancellation(token).ConfigureAwait(false);
            if (!original.ContentEquals(source)) document = document.WithText(source);
            var root = await document.GetSyntaxRootAsync(token).WithCancellation(token).ConfigureAwait(false);
            if (root == null) return null;
            var model = await document.GetSemanticModelAsync(token).WithCancellation(token).ConfigureAwait(false);
            if (model == null) return null;
            if (mode == Mode.Automatic)
            {
                if (AutomaticRoslyn(root, model, source, position!.Value, token) is { } match) entries.Add(match);
                return entries;
            }
            var point = position.HasValue ? TokenAt(root, position.Value) : default;
            var nodes = mode == Mode.Outline ? root.DescendantNodes() : point.Parent?.AncestorsAndSelf() ?? Enumerable.Empty<SyntaxNode>();
            var declared = new HashSet<(ISymbol, TextSpan)>();
            var operations = kinds == null || kinds.Contains("roslyn." + SymbolKind.Local) || kinds.Contains("roslyn." + MethodKind.AnonymousFunction);
            foreach (var node in nodes)
            {
                token.ThrowIfCancellationRequested();
                if (node.Span.IsEmpty || (mode != Mode.Outline && !Around(source, node.Span, position!.Value))) continue;
                var symbol = Declared(model, node, token);
                var operation = operations && symbol is ILocalSymbol && node.Language == LanguageNames.CSharp
                    ? model.GetOperation(node, token) : null;
                if (operation is not IForEachLoopOperation && symbol != null && !symbol.IsImplicitlyDeclared && Category(symbol) is string category)
                {
                    if (kinds != null && !kinds.Contains(RoslynKind(symbol))) continue;
                    var declaration = WholeDeclaration(model, node, symbol, token);
                    if (declared.Add((symbol, declaration.Span))) entries.Add(Declaration(symbol, declaration, category));
                    continue;
                }
                if (!operations) continue;
                operation ??= model.GetOperation(node, token);
                if (operation == null || operation.IsImplicit || operation.Syntax != node) continue;
                // C# declares a single iteration variable on the loop itself, but declares
                // deconstructed variables on child nodes. Both forms expose the locals here.
                if (operation is IForEachLoopOperation loop && node.Language == LanguageNames.CSharp)
                {
                    foreach (var local in loop.Locals)
                    {
                        if (local.IsImplicitlyDeclared) continue;
                        var variable = Declaration(local, node, Category(local)!, identifierOnly: true);
                        if (!variable.Span.IsEmpty && declared.Add((local, variable.Span))) entries.Add(variable);
                    }
                }
                if (operation is IVariableDeclarationGroupOperation group && group.Declarations.Length == 1 && group.Declarations[0].Declarators.Length == 1)
                {
                    var local = group.Declarations[0].Declarators[0].Symbol;
                    if (!local.IsImplicitlyDeclared && declared.Add((local, node.Span))) entries.Add(Declaration(local, node, Category(local)!));
                    continue;
                }
                if (operation is IAnonymousFunctionOperation lambda)
                {
                    var label = Pick("람다", "Lambda");
                    entries.Add(new Entry(node.Span, label, label) { Symbol = lambda.Symbol, Detail = Header(source, node.Span) });
                    continue;
                }
                if (kinds != null) continue;
                var block = operation.Kind switch
                {
                    OperationKind.Conditional when operation.Type == null => Pick("조건", "Conditional"),
                    OperationKind.Loop => Pick("반복", "Loop"),
                    OperationKind.Switch or OperationKind.SwitchCase => Pick("분기", "Branch"),
                    OperationKind.Try or OperationKind.CatchClause => Pick("예외 처리", "Exception handling"),
                    OperationKind.Block or OperationKind.Using or OperationKind.Lock => Pick("블록", "Block"),
                    _ => null,
                };
                if (block != null) entries.Add(new Entry(node.Span, block, block) { Range = true, Detail = Header(source, node.Span) });
            }
            if (mode == Mode.Current && !point.Span.IsEmpty && point.Span.Start <= position!.Value && point.Span.End >= position.Value)
            {
                ISymbol? symbol;
                try
                {
                    symbol = await SymbolFinder.FindSymbolAtPositionAsync(model, point.Span.Start, document.Project.Solution.Workspace, token)
                        .WithCancellation(token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ProviderError(ex)) { incomplete?.Invoke(); return entries; }
                if (symbol != null && Category(symbol) != null && !symbol.Locations.Any(l => l.SourceTree == root.SyntaxTree && l.SourceSpan.OverlapsWith(point.Span)))
                {
                    symbol = (symbol as IMethodSymbol)?.ReducedFrom ?? symbol;
                    entries.Add(new Entry(point.Span, Display(symbol), Pick("사용 위치", "Use"))
                    {
                        Range = true, Name = point.Span, Symbol = symbol.OriginalDefinition, Model = model, Detail = Qualified(symbol),
                    });
                }
            }
            return entries;
        }

        internal static void SetSymbol(ScopeItem item, ISymbol symbol, string identity)
        {
            ScopeRelations.SetCapabilities(item, symbol);
            SetIdentity(item, RoslynKind(symbol), identity);
        }

        private static void SetIdentity(ScopeItem item, string kind, string id)
        {
            var range = item.Target.Range!;
            range.SymbolKind = kind;
            range.SymbolId = id;
            var name = item.NameRange;
            if (name == null || name.StartLine != name.EndLine) return;
            range.NameLine = name.StartLine;
            range.NameColumn = name.StartColumn;
            range.NameLength = name.EndColumn - name.StartColumn;
        }

        // Only for coordinates just captured from this very snapshot, not restored or external targets.
        internal static TextSpan OffsetSpan(ITextSnapshot snapshot, WorkRange range) => TextSpan.FromBounds(
            snapshot.GetLineFromLineNumber(range.StartLine).Start.Position + range.StartColumn,
            snapshot.GetLineFromLineNumber(range.EndLine).Start.Position + range.EndColumn);

        private static async Task<List<ScopeItem>> CurrentAsync(EditorChatSelection chat, PathGuard guard, ComposerPrefillFile file, SourceText source, ITextSnapshot snapshot,
            SnapshotSpan[]? selection, int position, List<Entry> entries, Document? document, SymbolIds identities, CancellationToken token, Action? incomplete)
        {
            var items = new List<ScopeItem>();
            var keys = new HashSet<string>(StringComparer.Ordinal);
            void Add(ScopeItem item) { if (keys.Add(item.Key)) items.Add(item); }
            if (selection != null)
            {
                var label = Pick("선택 영역", "Selection");
                foreach (var span in selection)
                    if (!span.IsEmpty) Add(new ScopeItem(ScopeSpan.Capture(span, file.FullPath, label, projectPath: file.ProjectPath), label, label));
            }
            var line = CodeScopeSelection.TrimmedLine(snapshot.GetLineFromPosition(position));
            if (line.Length > 0 && !entries.Any(e => e.Range && e.Symbol == null && e.Span.Start == line.Start && e.Span.Length == line.Length))
            {
                var label = Pick("현재 줄", "Current line");
                Add(new ScopeItem(ScopeSpan.Capture(new SnapshotSpan(snapshot, line), file.FullPath, label, projectPath: file.ProjectPath), label, label));
            }
            // An explicit selection or line can be a complete declaration, a use, or arbitrary text.
            // Resolve each once while loading, before the picker asks which commands to display.
            if (items.Count != 0 && document?.SupportsSemanticModel == true)
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
                limit.CancelAfter(5000);
                try
                {
                    var original = await document.GetTextAsync(limit.Token).WithCancellation(limit.Token).ConfigureAwait(false);
                    var active = original.ContentEquals(source) ? document : document.WithText(source);
                    var spans = items.Select(item => OffsetSpan(snapshot, item.Target.Range!)).ToArray();
                    var symbols = await ScopeRelations.MenuSymbolsAsync(active, spans, limit.Token).WithCancellation(limit.Token).ConfigureAwait(false);
                    for (int i = 0; i < items.Count; i++) items[i].SemanticRelations = symbols[i];
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested && limit.IsCancellationRequested) { incomplete?.Invoke(); }
                catch (Exception ex) when (ProviderError(ex)) { incomplete?.Invoke(); }
            }
            var current = Innermost(source, entries, position);
            var buffer = source.ToString();
            var expanded = new SymbolSet();
            foreach (var entry in entries.OrderBy(e => e.Span.Length))
            {
                token.ThrowIfCancellationRequested();
                var item = ToItem(file, source, entry, buffer);
                item.IsCurrent = entry == current;
                Add(item);
                if (document == null || entry.Symbol == null || entry.Symbol is INamespaceSymbol || !expanded.Add(entry.Symbol)) continue;
                var symbol = entry.Symbol;
                var other = symbol is IMethodSymbol method ? method.PartialDefinitionPart ?? method.PartialImplementationPart : null;
                if (!entry.Range && symbol.DeclaringSyntaxReferences.Length < 2 && other == null) continue;
                var parts = new List<ScopeItem>();
                var complete = true;
                var references = symbol.DeclaringSyntaxReferences.Select(r => (Reference: r, Symbol: symbol));
                if (other != null) references = references.Concat(other.DeclaringSyntaxReferences.Select(r => (Reference: r, Symbol: (ISymbol)other)));
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var (reference, partSymbol) in references)
                {
                    token.ThrowIfCancellationRequested();
                    var tree = reference.SyntaxTree;
                    var sameFile = VsAdapterContext.SamePath(tree.FilePath, file.FullPath);
                    // WithText creates a new solution when the editor leads Roslyn; the active tree then isn't in the old solution.
                    var owner = document.Project.Solution.GetDocument(tree) ?? (sameFile ? document : null);
                    if (owner == null || !guard.TryResolve(owner.FilePath, out var path, out _) || !File.Exists(path)) { complete = false; continue; }
                    var text = source;
                    if (!sameFile)
                    {
                        try
                        {
                            var authorized = await chat.Session.ReadWorkTargetBufferAsync(guard.Root, path, token).ConfigureAwait(false);
                            text = SourceText.From(authorized);
                            if (!text.ContentEquals(await tree.GetTextAsync(token).ConfigureAwait(false))) { complete = false; continue; }
                        }
                        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is InvalidOperationException)
                        {
                            complete = false;
                            continue;
                        }
                    }
                    var node = await reference.GetSyntaxAsync(token).ConfigureAwait(false);
                    if (node.Span.IsEmpty) { complete = false; continue; }
                    if (entry.Model is SemanticModel origin && origin.SyntaxTree == tree) node = WholeDeclaration(origin, node, partSymbol, token);
                    else if (owner.TryGetSemanticModel(out var model) && model.SyntaxTree == tree) node = WholeDeclaration(model, node, partSymbol, token);
                    var project = owner.Project.FilePath;
                    if (VsAdapterContext.IsFilePath(project) && !guard.TryResolve(project, out _, out _)) { complete = false; continue; }
                    if (!VsAdapterContext.IsFilePath(project) || !File.Exists(project)) project = null;
                    var iteration = partSymbol is ILocalSymbol && entry.Model?.SyntaxTree == tree &&
                        node.Language == LanguageNames.CSharp && entry.Model.GetOperation(node, token) is IForEachLoopOperation;
                    var declaration = Declaration(partSymbol, node, Category(partSymbol)!, iteration);
                    declaration.Identity = identities.Get(partSymbol, token);
                    var part = ToItem(FileTarget(guard, path, project), text, declaration, text.ToString());
                    if (seen.Add(part.Key)) parts.Add(part);
                    // A recursive use must not pull its enclosing declaration ahead of intervening scopes.
                    if (!sameFile || !entries.Any(e => !e.Range && e.Span == declaration.Span && e.Symbol != null && SymbolCompare.Default.Equals(partSymbol, e.Symbol))) Add(part);
                }
                if (!complete) incomplete?.Invoke();
                if (complete && parts.Count > 1)
                {
                    Add(new ScopeItem(parts[0].Target, Pick("모든 선언 · ", "All declarations · ") + entry.Label, parts[0].Category)
                    {
                        NameRange = parts[0].NameRange, SemanticRelations = parts[0].SemanticRelations, ResolvedSymbol = parts[0].ResolvedSymbol,
                        AllDeclarations = parts.Select(p => p.Target).ToList(), Detail = string.Join(Environment.NewLine, parts.Select(p => p.Target.Path)),
                    });
                }
            }
            var fileName = Path.GetFileName(file.FullPath);
            Add(new ScopeItem(file, fileName, Pick("파일", "File")) { Detail = file.FullPath });
            if (file.ProjectPath != null)
            {
                var project = FileTarget(guard, file.ProjectPath, null);
                project.Kind = "project";
                Add(new ScopeItem(project, Path.GetFileNameWithoutExtension(project.FullPath), Pick("프로젝트", "Project")) { Detail = project.FullPath });
            }
            return items;
        }

        private static List<ScopeItem> Outline(ComposerPrefillFile file, SourceText source, List<Entry> entries, int? position, CancellationToken token)
        {
            var result = new List<ScopeItem>();
            var stack = new Stack<(TextSpan Span, ScopeItem Item)>();
            var text = source.ToString(); // ReadAsync wraps a string. Hash spans directly instead of copying every nested body.
            var current = position.HasValue ? Innermost(source, entries, position.Value) : null;
            TextSpan? previous = null;
            foreach (var entry in entries.OrderBy(e => e.Span.Start).ThenByDescending(e => e.Span.Length).ThenBy(e => e.Range))
            {
                token.ThrowIfCancellationRequested();
                if (entry.Span == previous && entry.Range && entry.Estimated) continue;
                previous = entry.Span;
                var item = ToItem(file, source, entry, text);
                item.IsCurrent = entry == current;
                while (stack.Count != 0 && (stack.Peek().Span == entry.Span || !stack.Peek().Span.Contains(entry.Span))) stack.Pop();
                (stack.Count == 0 ? result : stack.Peek().Item.Children).Add(item);
                stack.Push((entry.Span, item));
            }
            return result;
        }

        private static ComposerPrefillFile FileTarget(PathGuard guard, string path, string? project) => new ComposerPrefillFile
        {
            FullPath = path, Path = guard.ToDisplayPath(path), ProjectPath = project,
        };

        private static ScopeItem ToItem(ComposerPrefillFile file, SourceText source, Entry entry, string? text = null)
        {
            var label = SingleLine(entry.Label);
            if (label.Length == 0) label = entry.Category;
            var target = new ComposerPrefillFile
            {
                FullPath = file.FullPath, Path = file.Path, ProjectPath = file.ProjectPath, Kind = entry.Range ? "range" : "symbol",
                Range = Coordinates(source, entry.Span, label, text),
            };
            var item = new ScopeItem(target, label, entry.Category)
            {
                Detail = entry.Detail ?? entry.Label, IsEstimated = entry.Estimated,
                CodeElementKind = entry.CodeElementKind,
                NameRange = !entry.Name.IsEmpty && entry.Span.Contains(entry.Name) ? Coordinates(source, entry.Name, label, text) : null,
            };
            if (entry.Symbol != null)
            {
                if (entry.Range) ScopeRelations.SetCapabilities(item, entry.Symbol);
                else SetSymbol(item, entry.Symbol, entry.Identity!);
            }
            else if (entry.Kind != null && entry.Identity != null) SetIdentity(item, entry.Kind, entry.Identity);
            return item;
        }

        internal static WorkRange Coordinates(SourceText source, TextSpan span, string label, string? text = null)
        {
            var lines = source.Lines.GetLinePositionSpan(span);
            return new WorkRange
            {
                StartLine = lines.Start.Line, StartColumn = lines.Start.Character, EndLine = lines.End.Line, EndColumn = lines.End.Character,
                Label = label, Fingerprint = text == null ? WorkRange.Hash(source.ToString(span)) : WorkRange.Hash(text, span.Start, span.Length),
            };
        }

        private static string Header(SourceText source, TextSpan span)
        {
            var end = Math.Min(source.Lines.GetLineFromPosition(span.Start).End, span.End);
            return source.ToString(new TextSpan(span.Start, Math.Min(end - span.Start, 512)));
        }

        internal static string SingleLine(string label)
        {
            var result = new StringBuilder(Math.Min(512, label.Length));
            var space = false;
            foreach (var c in label)
            {
                if (char.IsControl(c) || char.IsWhiteSpace(c)) { space = result.Length > 0; continue; }
                if (result.Length + (space ? 1 : 0) >= 512) break;
                if (space) result.Append(' ');
                result.Append(c);
                space = false;
            }
            if (result.Length != 0 && char.IsHighSurrogate(result[result.Length - 1])) result.Length--;
            return result.ToString();
        }

        /// <summary>Use the open document's hierarchy, or the explicitly selected project for a linked document.</summary>
        internal static EnvDTE.ProjectItem? ProjectItem(VsAdapterContext context, string path, string? projectPath, bool openOnly = false)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            try
            {
                var rdt = context.Rdt;
                if (rdt.IsMonikerValid(path))
                {
                    rdt.GetDocumentHierarchyItem(rdt.GetDocumentCookie(path), out var hierarchy, out var id);
                    if (hierarchy != null && (projectPath == null || VsAdapterContext.SamePath(HierarchyHelper.GetMkDocument(hierarchy, VSConstants.VSITEMID_ROOT), projectPath))
                        && VsAdapterContext.SamePath(HierarchyHelper.GetMkDocument(hierarchy, id), path)
                        && !SolutionAdapter.IsExcluded(hierarchy, id)
                        && HierarchyHelper.GetProperty(hierarchy, id, __VSHPROPID.VSHPROPID_ExtObject) is EnvDTE.ProjectItem open
                        && !SolutionAdapter.IsExcluded(open, path)) return open;
                }
                if (openOnly) return null; // FindProjectItem chooses an arbitrary link, unlike the open document hierarchy.
                var match = context.Dte.Solution.FindProjectItem(path);
                if (match != null && (projectPath == null || VsAdapterContext.SamePath(match.ContainingProject?.FullName, projectPath)) &&
                    !SolutionAdapter.IsExcluded(match, path)) return match;
                if (projectPath == null) return null;
                var none = Guid.Empty;
                if (ErrorHandler.Failed(context.Solution.GetProjectEnum((uint)__VSENUMPROJFLAGS.EPF_LOADEDINSOLUTION, ref none, out var projects))) return null;
                var buffer = new IVsHierarchy[1];
                while (projects.Next(1, buffer, out var count) == VSConstants.S_OK && count == 1)
                {
                    var hierarchy = buffer[0];
                    if (!(hierarchy is IVsProject project) || !VsAdapterContext.SamePath(HierarchyHelper.GetMkDocument(hierarchy, VSConstants.VSITEMID_ROOT), projectPath)) continue;
                    var priority = new VSDOCUMENTPRIORITY[1];
                    if (ErrorHandler.Succeeded(project.IsDocumentInProject(path, out var found, priority, out var id)) && found != 0 && priority[0] != VSDOCUMENTPRIORITY.DP_NonMember
                        && VsAdapterContext.SamePath(HierarchyHelper.GetMkDocument(hierarchy, id), path) && !SolutionAdapter.IsExcluded(hierarchy, id))
                        return HierarchyHelper.GetProperty(hierarchy, id, __VSHPROPID.VSHPROPID_ExtObject) as EnvDTE.ProjectItem;
                }
            }
            catch (Exception ex) when (ProviderError(ex)) { context.LogUnexpected("Resolving the editor project item", ex); }
            return null;
        }

        internal static bool HasCodeModel(VsAdapterContext context, string path, string? projectPath)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            try { return ProjectItem(context, path, projectPath)?.FileCodeModel != null; }
            catch (Exception ex) when (ProviderError(ex)) { return false; }
        }

        private static async Task<bool?> CodeModelAsync(JoinableTaskFactory jtf, EnvDTE.ProjectItem item, SourceText source, string path,
            int? position, Mode mode, List<Entry> entries, CancellationToken token)
        {
            await jtf.SwitchToMainThreadAsync(token);
            token.ThrowIfCancellationRequested();
            var elements = item.FileCodeModel?.CodeElements;
            if (elements == null) return null;
            var pending = new Stack<(EnvDTE.CodeElements Children, Entry? Parent)>();
            pending.Push((elements, null));
            var seen = new HashSet<(TextSpan, string?)>();
            var supplementRoot = false;
            var slice = Stopwatch.StartNew();
            while (pending.Count != 0)
            {
                token.ThrowIfCancellationRequested();
                var (children, parent) = pending.Pop();
                int count;
                try { count = children.Count; }
                catch (Exception ex) when (ProviderError(ex))
                {
                    if (parent == null) supplementRoot = true;
                    continue;
                }
                var failed = false;
                for (var i = 1; i <= count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    // FileCodeModel is synchronous and apartment-bound. Yield between calls on long traversals.
                    if (slice.ElapsedMilliseconds >= 12)
                    {
                        await TaskScheduler.Default;
                        await jtf.SwitchToMainThreadAsync(token);
                        slice.Restart();
                    }
                    var added = false;
                    try
                    {
                        var element = children.Item(i);
                        if (element == null) { failed = true; continue; }
                        if (element.ProjectItem is EnvDTE.ProjectItem owner && !VsAdapterContext.SamePath(owner.FileNames[1], path)) continue;
                        var entry = Element(element, source, parent, out var unavailable, position, mode);
                        if (unavailable) failed = true;
                        if (entry == null || (mode != Mode.Outline && !Around(source, entry.Span, position!.Value))) continue;
                        if (parent != null && (entry.Span == parent.Span || !parent.Span.Contains(entry.Span))) { failed = true; continue; }
                        if (!seen.Add((entry.Span, entry.Identity))) continue;
                        entries.Add(entry);
                        added = true;
                        entry.Incomplete = true; // Pending or unavailable. Only a successful enumeration (including zero) clears this.
                        if (element.Children is EnvDTE.CodeElements nested) pending.Push((nested, entry));
                    }
                    catch (Exception ex) when (ProviderError(ex)) { if (!added) failed = true; }
                }
                if (parent == null) supplementRoot = failed;
                else parent.Incomplete = failed;
            }
            return supplementRoot;
        }

        internal static ScopeItem? FromElement(EnvDTE.CodeElement element, ComposerPrefillFile file, SourceText source)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            // Native relation results arrive without their enclosing traversal. Reconstruct the same owner chain.
            var parents = new Stack<EnvDTE.CodeElement>();
            var seen = new HashSet<EnvDTE.CodeElement> { element };
            try
            {
                for (var current = element; current.Collection?.Parent is EnvDTE.CodeElement parent; current = parent)
                {
                    if (!seen.Add(parent)) return null;
                    parents.Push(parent);
                }
            }
            catch (Exception ex) when (ProviderError(ex)) { return null; }
            Entry? entry = null;
            while (parents.Count != 0)
            {
                entry = Element(parents.Pop(), source, entry, out _);
                if (entry == null) return null;
            }
            entry = Element(element, source, entry, out _);
            return entry == null ? null : ToItem(file, source, entry);
        }

        private static Entry? Element(EnvDTE.CodeElement element, SourceText source, Entry? parent, out bool unavailable,
            int? position = null, Mode mode = Mode.Outline)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            unavailable = false;
            var kind = element.Kind;
            var category = kind switch
            {
                EnvDTE.vsCMElement.vsCMElementNamespace => Pick("네임스페이스", "Namespace"),
                EnvDTE.vsCMElement.vsCMElementClass => Pick("클래스", "Class"),
                EnvDTE.vsCMElement.vsCMElementStruct => Pick("구조체", "Struct"),
                EnvDTE.vsCMElement.vsCMElementEnum => Pick("열거형", "Enum"),
                EnvDTE.vsCMElement.vsCMElementInterface => Pick("인터페이스", "Interface"),
                EnvDTE.vsCMElement.vsCMElementDelegate => Pick("대리자", "Delegate"),
                EnvDTE.vsCMElement.vsCMElementModule => Pick("모듈", "Module"),
                EnvDTE.vsCMElement.vsCMElementFunction => Pick("함수", "Function"),
                EnvDTE.vsCMElement.vsCMElementProperty => Pick("속성", "Property"),
                EnvDTE.vsCMElement.vsCMElementEvent => Pick("이벤트", "Event"),
                EnvDTE.vsCMElement.vsCMElementVariable => Pick("변수", "Variable"),
                EnvDTE.vsCMElement.vsCMElementLocalDeclStmt => Pick("지역 변수", "Local"),
                EnvDTE.vsCMElement.vsCMElementTypeDef or EnvDTE.vsCMElement.vsCMElementUnion => Pick("형식", "Type"),
                EnvDTE.vsCMElement.vsCMElementParameter => Pick("매개변수", "Parameter"),
                _ => null,
            };
            if (category == null) { unavailable = true; return null; }
            var span = Part(element, source, EnvDTE.vsCMPart.vsCMPartWholeWithAttributes) ?? Part(element, source, EnvDTE.vsCMPart.vsCMPartWhole);
            if (span == null) { unavailable = true; return null; }
            var name = Part(element, source, EnvDTE.vsCMPart.vsCMPartName);
            var label = element.Name;
            string? qualified = null;
            try { qualified = element.FullName; }
            catch (Exception ex) when (ProviderError(ex)) { }
            if (element is EnvDTE.CodeFunction function)
            {
                const EnvDTE.vsCMPrototype flags = EnvDTE.vsCMPrototype.vsCMPrototypeParamTypes | EnvDTE.vsCMPrototype.vsCMPrototypeParamNames;
                try
                {
                    var prototype = function.Prototype[(int)flags];
                    if (!string.IsNullOrWhiteSpace(prototype)) label = prototype;
                }
                catch (Exception ex) when (ProviderError(ex)) { } // Name is still usable without an overload prototype.
            }
            var member = kind is EnvDTE.vsCMElement.vsCMElementFunction or EnvDTE.vsCMElement.vsCMElementProperty or EnvDTE.vsCMElement.vsCMElementEvent
                or EnvDTE.vsCMElement.vsCMElementVariable or EnvDTE.vsCMElement.vsCMElementLocalDeclStmt or EnvDTE.vsCMElement.vsCMElementParameter;
            var automatic = member || (mode == Mode.Automatic && position.HasValue &&
                kind is EnvDTE.vsCMElement.vsCMElementClass or EnvDTE.vsCMElement.vsCMElementStruct or EnvDTE.vsCMElement.vsCMElementInterface
                    or EnvDTE.vsCMElement.vsCMElementEnum or EnvDTE.vsCMElement.vsCMElementDelegate or EnvDTE.vsCMElement.vsCMElementModule
                    or EnvDTE.vsCMElement.vsCMElementNamespace or EnvDTE.vsCMElement.vsCMElementTypeDef or EnvDTE.vsCMElement.vsCMElementUnion &&
                IsOnHeader(source, span.Value, name ?? default, position.Value));
            var symbolKind = "codeModel." + kind.ToString().Substring("vsCMElement".Length);
            var owner = kind == EnvDTE.vsCMElement.vsCMElementParameter ? parent?.Identity : OwnerIdentity(parent, source, span.Value);
            return new Entry(span.Value, label, category, member, automatic)
            {
                Name = name ?? default, CodeElementKind = kind, Kind = symbolKind,
                Detail = string.IsNullOrEmpty(qualified) ? label : qualified == label ? label : qualified + " · " + label,
                Identity = WorkRange.Hash(symbolKind + "\0" + owner + "\0" + qualified + "\0" + label),
            };
        }

        private static TextSpan? Part(EnvDTE.CodeElement element, SourceText source, EnvDTE.vsCMPart part)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            try
            {
                var start = Offset(element.GetStartPoint(part), source);
                var end = Offset(element.GetEndPoint(part), source);
                if (start >= 0 && end > start) return TextSpan.FromBounds(start, end);
            }
            catch (Exception ex) when (ProviderError(ex)) { }
            return null;
        }

        private static int Offset(EnvDTE.TextPoint? point, SourceText source)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (point == null) return -1;
            var line = point.Line - 1;
            var column = point.LineCharOffset - 1;
            if (line < 0 || line >= source.Lines.Count || column < 0 || column > source.Lines[line].Span.Length) return -1;
            return source.Lines[line].Start + column;
        }
    }

    internal static class SymbolCompare
    {
#if VS2017
        internal static readonly IEqualityComparer<ISymbol> Default = EqualityComparer<ISymbol>.Default;
#else
        internal static readonly IEqualityComparer<ISymbol> Default = SymbolEqualityComparer.Default;
#endif
    }

    internal sealed class SymbolSet : HashSet<ISymbol>
    {
        internal SymbolSet() : base(SymbolCompare.Default) { }
    }
}
