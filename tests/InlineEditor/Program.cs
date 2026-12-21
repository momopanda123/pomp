// Windows: dotnet run --project tests/InlineEditor/InlineEditor.csproj. No VS, window or model needed.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.CodeAnalysis.Text;
using Microsoft.VisualStudio.Text;
using Pomp.Hosting;
using Pomp.Tools;
using Pomp.Ui;
using Pomp.VisualStudio.Commands;
using Pomp.VisualStudio.Editor;

internal static class Program
{
    private static void Check(bool ok, string message) { if (!ok) throw new Exception(message); }
    private static void LetDispatcherSettle()
    {
        var frame = new DispatcherFrame();
        var stop = new DispatcherTimer(DispatcherPriority.ApplicationIdle) { Interval = TimeSpan.FromMilliseconds(500) };
        stop.Tick += (s, e) => { stop.Stop(); frame.Continue = false; };
        stop.Start(); Dispatcher.PushFrame(frame);
    }

    [STAThread]
    private static void Main()
    {
        ShortcutBindingChecks.Run();
        InlinePreviewCases.Run();
        NativeAnchorChecks.Run();
        NativeProviderChecks.Run();
        MenuCapabilityChecks.Run();
        DeclarationIdentities();
        ScannerIdentifiers();
        DeclarationProviders();
        ScopeSelections();
        ExplorerSelections();
        OutlineSelections();
        var requests = new List<CancellationToken>();
        InlineCompletionInput input = null!;
        input = new InlineCompletionInput(Dispatcher.CurrentDispatcher, () => requests.Add(input.BeginRequest()), debounceMs: 200);
        input.Restart(); input.Cancel(); LetDispatcherSettle();
        Check(requests.Count == 0, "Dismissal during debounce still issued a request");
        input.Restart(); input.Restart(); input.Restart(); LetDispatcherSettle();
        Check(requests.Count == 1 && !requests[0].IsCancellationRequested, "A burst must produce one live request");
        input.Restart();
        Check(requests[0].IsCancellationRequested, "Typing did not cancel an outstanding reply");
        LetDispatcherSettle(); input.Cancel();
        Check(requests.Count == 2 && requests[1].IsCancellationRequested, "Dismissal after dispatch did not cancel the second request");

        // Trailing-text suppression: never auto-complete when real trailing text already exists on the same line.
        Check(InlineCompletionInput.ShouldSuppressForSuffix("5"), "Editing before a digit must suppress completion");
        Check(InlineCompletionInput.ShouldSuppressForSuffix(" 15"), "Editing before spaced value must suppress completion");
        Check(InlineCompletionInput.ShouldSuppressForSuffix("bar)"), "Editing before an identifier must suppress completion");
        Check(InlineCompletionInput.ShouldSuppressForSuffix(".5"), "Editing before a decimal point must suppress completion");
        Check(InlineCompletionInput.ShouldSuppressForSuffix(" ; comment"), "Editing before a trailing comment must suppress completion");
        Check(InlineCompletionInput.ShouldSuppressForSuffix(" + 1;"), "Editing before an expression tail must suppress completion");
        Check(!InlineCompletionInput.ShouldSuppressForSuffix(""), "EOL must allow completion");
        Check(!InlineCompletionInput.ShouldSuppressForSuffix(")"), "Before closing paren must allow completion");
        Check(!InlineCompletionInput.ShouldSuppressForSuffix(");"), "Before closing paren+semicolon must allow completion");
        Check(!InlineCompletionInput.ShouldSuppressForSuffix("\"),"), "Before auto-closed string+paren+comma must allow completion");
        Check(!InlineCompletionInput.ShouldSuppressForSuffix("   "), "Before trailing whitespace must allow completion");
        Check(!InlineCompletionInput.ShouldSuppressForSuffix(" ) ; "), "Spaces between auto-closed delimiters are not code");

        // Overlap trimming for INI / config files and code: strip repeated prefix, suffix, and existing next lines.
        Check(InlineCompletionInput.FitSuggestion("ksize=15\r\nwidth=2.0\r\noffset=1.0", "ksize=1", "", new[] { "width=2.0", "offset=1.0" }, "\r\n", singleLineOnly: true) == "5",
            "INI completion must stay single-line and strip echoed prefix");
        Check(InlineCompletionInput.FitSuggestion("5\nwidth=2.0\noffset=1.0", "ksize=1", "", new[] { "width=2.0", "offset=1.0" }, "\r\n", singleLineOnly: false) == "5",
            "Multiline completion must drop lines that duplicate existing following lines");
        Check(InlineCompletionInput.FitSuggestion("    int x = 1;", "    ", "", Array.Empty<string>(), "\r\n", singleLineOnly: false) == "int x = 1;",
            "Repeated leading indentation on blank lines must be stripped");
        Check(InlineCompletionInput.FitSuggestion("x);\nnext();", "foo(", ");", Array.Empty<string>(), "\r\n", singleLineOnly: false) == "x",
            "Mid-line completion must stay single-line and strip overlapping same-line suffix");
        Check(InlineCompletionInput.FitSuggestion("\nwidth=2.0", "ksize=15", "", new[] { "width=2.0" }, "\r\n", singleLineOnly: false) == "",
            "Redundant next-line-only suggestion must be dropped");
        static string Insert(string prefix, string proposal, string suffix, params string[] following) =>
            prefix + InlineCompletionInput.FitSuggestion(proposal, prefix, suffix, following, "\r\n", false) + suffix;
        Check(Insert("foo(", "bar()", ");") == "foo(bar());", "Nested call lost its own closing parenthesis");
        Check(Insert("foo(", "bar()", ")") == "foo(bar())", "The existing close belongs to the outer call");
        Check(Insert("foo(", "check(a<b)", ");") == "foo(check(a<b));", "A comparison hid the nested call's close");
        Check(Insert("foo(", "check(/* ) */ x)", ");") == "foo(check(/* ) */ x));", "A comment changed the nesting");
        Check(Insert("foo(", "bar());", ");") == "foo(bar());", "Remove the echoed outer close only");
        Check(Insert("foo(", "bar();", ");") == "foo(bar());", "A repeated semicolon must not consume the inner close");
        Check(Insert("foo(", "x);", " ) ; ") == "foo(x ) ; ", "Preserve the editor's spaces between closing delimiters");
        Check(Insert("foo(", "bar(\")\")", ")") == "foo(bar(\")\"))", "A quoted parenthesis changed the nesting");
        Check(Insert("a[", "map[key]", "];") == "a[map[key]];", "Nested index lost its bracket");
        Check(Insert("List<", "List<int>", ">") == "List<int>", "A complete echoed generic type must not be repeated");
        Check(Insert("Map<", "List<int>", ">") == "Map<List<int>>", "A nested type lost its own close");
        Check(Insert("call(\"", "value\");", "\");") == "call(\"value\");", "A repeated auto-close quote and parenthesis were duplicated");
        Check(Insert("/", "/ hello", "") == "// hello" && Insert("+", "+n", "") == "++n", "Dropped part of a comment or operator");
        Check(Insert("x = ", "42;\ny = 1;", "  ") == "x = 42;  ", "Trailing whitespace moved onto the next line");

        const string nested = "if (x) {\r\n  log();\r\n}";
        Check(Insert("", nested, "", "}") == nested, "An existing outer brace consumed the new inner brace");
        Check(Insert("", nested + "\nfinish();\n}", "", "}") == nested + "\r\nfinish();", "An inner brace truncated the rest of the insertion");
        Check(Insert("", "a();\nb();\nc();", "", "b();", "other();") == "a();\r\nb();\r\nc();", "An internal matching statement truncated a distinct tail");
        Check(Insert("", "a();\n\nb();\nc();\n", "", "", "  b();", "c();") == "a();", "A repeated multiline tail or its blank separator remained");
        Check(InlineCompletionInput.ExpandTabs("\tfoo\tbar", 0, 4) == "    foo bar", "Tab expansion must align to tab stops");
        Check(!InlineCompletionInput.IsImeComposition("a", "", "", ""), "Plain ASCII PreviewTextInputStart must not be treated as IME composition");
        Check(!InlineCompletionInput.IsImeComposition("", "\b", "", ""), "Control text input must not be treated as IME composition");
        Check(InlineCompletionInput.IsImeComposition("", "", "", "ㄱ"), "Active Hangul composition text must be treated as IME composition");
        Check(InlineCompletionInput.IsImeComposition("", "", "", ""), "Empty composition start without final text must be treated as IME composition");

        // Apply the actual Ctrl+Right/Tab split at a caret in the middle of a real WPF text buffer.
        const string source = "call();\r\nNEXT", suggestion = "  first +\r\n  second";
        var editor = new TextBox { Text = source, CaretIndex = 5, AcceptsReturn = true };
        var prefix = InlineCompletionInput.Take(suggestion, false, out var remainder);
        Check(editor.Text == source && prefix == "  first", "Preparing a preview or one word changed the document");
        editor.SelectedText = prefix; editor.Select(5 + prefix.Length, 0);
        Check(editor.Text == "call(  first);\r\nNEXT" && remainder == " +\r\n  second", "Partial accept lost the suffix or remainder");
        editor.SelectedText = InlineCompletionInput.Take(remainder, true, out var empty);
        Check(editor.Text == "call(" + suggestion + ");\r\nNEXT" && empty == "", "Accepting the remainder changed existing source");
        Check(InlineCompletionInput.Take("\r\n  ", false, out empty) == "\r\n  " && empty == "", "Whitespace-only remainder stalled");
        Check(InlineCompletionInput.Take("  \U0001F600!", false, out remainder) == "  \U0001F600" && remainder == "!", "Split a surrogate pair");

        const string preview = "alpha\r\n  longer second line\r\n  third line";
        var (firstLine, extraLines) = InlineCompletionGhost.SplitLines(preview);
        Check(firstLine == "alpha" && extraLines.Length == 2 && extraLines[0] == "  longer second line" && extraLines[1] == "  third line",
            "Multiline ghost must split first line from overlay extra lines");
        foreach (double em in new[] { 12d, 21d })
        {
            var face = new Typeface("Consolas");
            var one = new TextBlock { Text = "M", FontFamily = face.FontFamily, FontSize = em };
            one.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            double line = one.DesiredSize.Height;
            double rowHeight = line + 2;
            var tag = InlineCompletionGhost.CreateTag(firstLine, extraLines.Length, face, em, Brushes.Gray, .75 * line, line, rowHeight, PositionAffinity.Successor);
            var ghost = (TextBlock)tag.Adornment;
            Check(tag.Affinity == PositionAffinity.Successor, "Ghost tag must use Successor affinity so the caret stays before the ghost");
            Check(tag.TextHeight == line && Math.Abs(tag.BottomSpace!.Value - extraLines.Length * rowHeight) < 0.01,
                "Multiline ghost must reserve exact bottomSpace for extra overlay lines using rowHeight");
            Check(ghost.Text == firstLine && ghost.FontStyle == FontStyles.Italic && Math.Abs(ghost.Opacity - InlineCompletionGhost.GhostOpacity) < 0.01,
                "Inline ghost must render only line 1 with distinct italic low-opacity styling");
            // Leading-newline suggestion must reserve zero horizontal width on line 1 while reserving bottomSpace.
            var leadingNewlineTag = InlineCompletionGhost.CreateTag("", 2, face, em, Brushes.Gray, .75 * line, line, rowHeight, PositionAffinity.Successor);
            Check(((FrameworkElement)leadingNewlineTag.Adornment).Width == 0 && Math.Abs(leadingNewlineTag.BottomSpace!.Value - 2 * rowHeight) < 0.01,
                "Leading-newline ghost must not push line-1 text horizontally");
        }

        // Code captions stay strictly on the overlay layer (never focusable, clamped when wider than viewport).
        var reqButton = new Button { Content = "AI 설명", FontSize = 10, Focusable = false, IsTabStop = false };
        var strip = new CaptionStrip(reqButton, "이 메서드는 입력 문자열을 검증하고 정규화합니다.");
        Check(!strip.Focusable && !strip.IsTabStop, "CaptionStrip must never accept keyboard focus or Tab stop");
        CaptionPlacement.Place(strip, controlsRight: 100, viewportRight: 900, textTop: 20, textHeight: 18, out var clippedWide);
        Check(!clippedWide && double.IsPositiveInfinity(strip.MaxWidth) && Canvas.GetLeft(strip) == 116,
            "Caption that fits in viewport should not be clipped");
        CaptionPlacement.Place(strip, controlsRight: 100, viewportRight: 200, textTop: 20, textHeight: 18, out var clippedNarrow);
        Check(clippedNarrow && Math.Abs(strip.MaxWidth - 84) < 0.01 && Canvas.GetLeft(strip) == 116,
            "Caption wider than viewport must clamp to remaining viewport width");
        CaptionPlacement.Place(strip, controlsRight: 250, viewportRight: 200, textTop: 20, textHeight: 18, out var clippedOffscreen);
        Check(clippedOffscreen && strip.MaxWidth == 0,
            "Offscreen caption must clamp MaxWidth to 0 so overlay is skipped while Quick Info remains available");

        Console.WriteLine("PASS: one-shot debounce, stale request cancellation, partial/remainder insertion, offscreen multiline layout, and overlay-only code caption placement.");
    }

    private static void DeclarationIdentities()
    {
        var core = MetadataReference.CreateFromFile(typeof(object).Assembly.Location);
        string[] Resolve(string body)
        {
            var tree = CSharpSyntaxTree.ParseText("class C { void Run(bool yes) { " + body + " } }");
            var compilation = CSharpCompilation.Create("Test", new[] { tree }, new[] { core });
            var model = compilation.GetSemanticModel(tree);
            var ids = new ScopeDeclarations.SymbolIds();
            var result = new List<string>();
            foreach (var node in tree.GetRoot().DescendantNodes())
            {
                ISymbol? symbol = node switch
                {
                    VariableDeclaratorSyntax variable when variable.Identifier.Text == "value" => model.GetDeclaredSymbol(variable),
                    LocalFunctionStatementSyntax function => model.GetDeclaredSymbol(function),
                    LambdaExpressionSyntax lambda => ((IAnonymousFunctionOperation)model.GetOperation(lambda)!).Symbol,
                    _ => null
                };
                if (symbol != null) result.Add(ids.Get(symbol, CancellationToken.None));
            }
            return result.ToArray();
        }

        const string block = "{ int value = 1; int Get() => value; System.Func<int> read = () => value; }";
        var twins = Resolve(block + block);
        Check(twins.Length == 6 && twins.Distinct().Count() == 6, "Sibling blocks merged identical locals, local functions or lambdas");
        Check(twins.SequenceEqual(Resolve("yes = !yes; " + block + block)), "Moving unchanged sibling declarations broke their identities");
        Check(!twins.Intersect(Resolve(block)).Any(), "A deleted indistinguishable sibling rebound to the sole survivor");
        var left = "if (yes) " + block;
        var right = "if (!yes) " + block;
        var branches = Resolve(left + right);
        var survivor = Resolve(right);
        Check(branches.Skip(3).SequenceEqual(survivor) && !branches.Take(3).Intersect(survivor).Any(),
            "A conditional branch lost its own declarations or acquired its deleted sibling's identities");
    }

    private static void ScannerIdentifiers()
    {
        static void Names(string path, string source, params string[] names)
        {
            var declarations = SourceDeclarations.Find(path, source)!;
            Check(declarations.Count == names.Length, "Incorrect scanner declaration count: " + path);
            for (int i = 0; i < names.Length; i++)
            {
                var entry = declarations[i];
                Check(entry.NameStart >= entry.Start && entry.NameStart + entry.NameLength <= entry.Start + entry.HeaderLength &&
                    source.Substring(entry.NameStart, entry.NameLength) == names[i], "Missing or incorrect Peek/search identifier: " + path);
            }
        }
        Names("entry.py", "# \U00020000\r\nclass Service:\r\n    async def 만들기(self):\r\n        return 1", "Service", "만들기");
        Names("entry.ts", "export function\ncreate<T>(input: T) { return input; }", "create");
        Names("entry.cpp", "template<class T>\nT convert(T value) { return value; }", "convert");
        Names("entry.cs", "class Item { public Item Copy() => new Item(); public int Count { get; } }", "Item", "Copy", "Count");
        var source = "class Order { public Order /* Order */ Order() { return null; } }";
        var method = SourceDeclarations.Find("entry.java", source)!.Last();
        Check(method.NameStart == source.LastIndexOf("Order", StringComparison.Ordinal) && method.NameLength == 5,
            "The scanner guessed the declaration name from its return type or comment");
    }

    private static void DeclarationProviders()
    {
        const string code = "class A { void Hidden() {} }\nclass B {\n  [Attr] void Tagged() {}\n  void Plain() {}\n\n}";
        var source = SourceText.From(code);
        var scan = SourceDeclarations.Find("B.cs", code)!;
        var tagged = scan.Single(d => d.Name.Contains("Tagged"));
        var start = code.IndexOf("[Attr]", StringComparison.Ordinal);
        var tags = new[] { new SourceDeclaration(false, 3, start, tagged.Start + tagged.Length - start, "IDE member") };
        var entries = new List<ScopeDeclarations.Entry>();
        ScopeDeclarations.Supplement(entries, false, tags, scan, source, code, null, CancellationToken.None);
        Check(entries.Count == 0, "A successful empty provider was supplemented by inferred declarations");
        foreach (var type in scan.Where(d => d.IsType))
            entries.Add(new ScopeDeclarations.Entry(new TextSpan(type.Start, type.Length), type.Name, "Type") { Incomplete = type.Name == "class B" });
        ScopeDeclarations.Supplement(entries, false, tags, scan, source, code, null, CancellationToken.None);
        Check(entries.Count == 4 && !entries.Any(e => e.Label.Contains("Hidden")), "A failed child collection leaked into an authoritative empty sibling");
        var member = ScopeDeclarations.Innermost(source, entries, tagged.Start, membersOnly: true);
        Check(member is { Range: true, Structure: true } && member.Span.Start == start && source.ToString(member.Name) == "Tagged",
            "A scanner replaced an IDE range, promoted a fold to a symbol, or lost its independently verified name");
        var plain = ScopeDeclarations.Innermost(source, entries, code.IndexOf("Plain", StringComparison.Ordinal), membersOnly: true);
        Check(plain is { Range: false, Estimated: true } && source.ToString(plain.Name) == "Plain", "Untagged member lost its identifier or declaration");
        Check(ScopeDeclarations.Innermost(source, entries, code.IndexOf("class B", StringComparison.Ordinal), membersOnly: true) == null &&
            ScopeDeclarations.Innermost(source, entries, code.Length - 2, membersOnly: true) == null, "Automatic selection expanded to the enclosing type");
        const string nested = "def outer():\n    def inner():\n        pass";
        entries.Clear();
        ScopeDeclarations.Supplement(entries, true, new[] { new SourceDeclaration(false, 1, 0, nested.Length, "outer") },
            SourceDeclarations.Find("nested.py", nested), SourceText.From(nested), nested, null, CancellationToken.None);
        Check(entries.Count == 2 && nested.Substring(entries[1].Name.Start, entries[1].Name.Length) == "inner",
            "A shared dedent hid the last nested declaration behind its enclosing fold");
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        try { ScopeDeclarations.Supplement(entries, true, tags, scan, source, code, null, stop.Token); }
        catch (OperationCanceledException) { return; }
        throw new Exception("Canceled discovery continued into supplemental analysis");
    }

    private static void ExplorerSelections()
    {
        var root = System.IO.Directory.CreateDirectory(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "pomp-scope-" + Guid.NewGuid().ToString("N")));
        try
        {
            var project = System.IO.Path.Combine(root.FullName, "App.csproj");
            var file = System.IO.Path.Combine(root.FullName, "App.cs");
            System.IO.File.WriteAllText(project, "<Project />");
            System.IO.File.WriteAllText(file, "class App {}");
            var targets = FileCommandSelection.Collect(new[] { (project, "project"), (project, (string?)null), (root.FullName, "folder"), (file, null), (file.ToUpperInvariant(), null) },
                entry => ((string, string?))entry);
            Check(targets.Count == 4 && targets[0].Kind == "project" && targets[1].Kind == null &&
                targets[2].Kind == "folder" && targets[3].FullPath == file, "Explorer merged a project node with a physical descriptor or dropped ordered mixed targets");
            var workspace = root.FullName + System.IO.Path.DirectorySeparatorChar;
            var roots = FileCommandSelection.Collect(new[] { (workspace, "solution"), (workspace, "folder"), (workspace, "solution") },
                entry => ((string, string?))entry);
            Check(roots.Count == 2 && roots[0].Kind == "solution" && roots[0].FullPath == workspace &&
                roots[1].Kind == "folder" && roots[1].FullPath == root.FullName &&
                FileCommandSelection.Create(workspace, "solution", project) is { ProjectPath: null },
                "An Open Folder workspace was dropped, merged with its physical folder, or attributed to a project");
            var linkedProject = System.IO.Path.Combine(root.FullName, "Linked.csproj");
            System.IO.File.WriteAllText(linkedProject, "<Project />");
            var a = ScopeItem.From(FileCommandSelection.Create(file, null, project)!);
            var b = ScopeItem.From(FileCommandSelection.Create(file, null, linkedProject)!);
            Check(a.Key != b.Key && a.Target.ProjectPath == project && b.Target.ProjectPath == linkedProject,
                "A linked file cannot be independently selected in its two projects");
            Check(FileCommandSelection.Create("virtual", "folder") == null && FileCommandSelection.Create("C:virtual", null) == null,
                "A relative moniker was interpreted as a physical target");
            Check(FileCommandSelection.ResolveOrigin(FileCommandOrigin.SolutionExplorerMenu, false, true) == FileCommandOrigin.SolutionExplorerMenu &&
                FileCommandSelection.ResolveOrigin(FileCommandOrigin.ActiveWindow, false, false) == FileCommandOrigin.None,
                "A command in a tool window was routed to the last editor");
        }
        finally { root.Delete(recursive: true); }
        Console.WriteLine("PASS: mixed Explorer targets, descriptor identity, virtual paths and stale focus.");
    }

    private static ScopeTree OutlineSelections()
    {
        static ScopeItem Method(string label, int line, string body) => new ScopeItem(new ComposerPrefillFile
        {
            FullPath = @"C:\app\Order.cs", Kind = "symbol", Range = new WorkRange
            {
                StartLine = line, EndLine = line + 2, EndColumn = 1, Label = label, Fingerprint = WorkRange.Hash(body),
            },
        }, label, "Method");
        var parent = new ScopeItem(new ComposerPrefillFile { FullPath = @"C:\app\Order.cs" }, "Order", "Class");
        var save = Method("Save(Order order)", 21, "Save(order);");
        save.IsCurrent = true;
        var other = Method("Save(int id)", 13, "Save(id);");
        var read = Method("Load()", 4, "Open();");
        parent.Children.AddRange(new[] { read, other, save });
        var root = new[] { parent };
        var tree = new ScopeTree(() => { }, _ => { }, _ => { }, (_, __) => { });
        tree.Display(root, "Save", "Method", false, false);
        tree.SelectResults();
        Check(tree.CheckCount == 2 && tree.CheckedItems[0] == other && tree.CheckedItems[1] == save, "Select all included the filtered parent, hidden sibling or wrong overload");
        tree.Display(root, "", null, false, false);
        var size = new Size(270, 150);
        using var presentation = new System.Windows.Interop.HwndSource(new System.Windows.Interop.HwndSourceParameters("POMP outline", 270, 150)
            { WindowStyle = unchecked((int)0x80000000) });
        presentation.RootVisual = tree;
        tree.ApplyTemplate();
        tree.Measure(size);
        tree.Arrange(new Rect(size));
        tree.UpdateLayout();
        LetDispatcherSettle();
        var top = (TreeViewItem)tree.ItemContainerGenerator.ContainerFromIndex(0);
        Check(top != null, "The root outline row was not realized");
        var row = (TreeViewItem)top!.ItemContainerGenerator.ContainerFromIndex(1);
        Check(row != null && row.ActualHeight > 0 && System.Windows.Automation.AutomationProperties.GetName(row).Contains(other.Label),
            "The filtered outline did not restore a real, accessible child row");
        var check = FindCheck(row!);
        check.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent, check));
        Check(tree.CheckCount == 1 && tree.CheckedItems[0] == save, "Unchecking a single overload changed the other selection");
        parent.Children[2] = Method(save.Label, 21, "Gone(order);");
        tree.Reconcile(root);
        Check(tree.CheckCount == 0, "A changed declaration inherited the old check at the same coordinates");
        parent.Children[2] = save;
        tree.Reset(new[] { other, save });
        tree.Display(root, "", null, true, false);
        tree.UpdateLayout();
        presentation.RootVisual = null;

        var folder = ScopeItem.From(new ComposerPrefillFile { FullPath = @"C:\app", Kind = "folder" });
        var initial = new[] { folder, save, parent, other, save };
        tree.Reset(initial);
        tree.Display(new[] { parent }, "", null, false, true, filtered: true);
        Check(tree.CheckCount == 4 && tree.ResultCount == 4, "A pending search reset checks or inserted the hidden folder into filtered results");
        tree.Reconcile(new[] { folder }, preserveMissing: true);
        tree.Display(new[] { folder }, "", null, false, true);
        Check(tree.ResultCount == 4 && tree.CheckedItems[0] == folder && tree.CheckedItems[1] == save &&
            tree.CheckedItems[2] == parent && tree.CheckedItems[3] == other, "Reopening a partial solution lost or reordered explicit mixed targets");
        tree.ClearChecks();
        tree.SelectResults();
        Check(tree.CheckCount == 4 && tree.IsChecked(other) && tree.IsChecked(save), "Missing symbols could not be selected again individually");

        const string owner = @"C:\app\App.csproj";
        save.Target.ProjectPath = other.Target.ProjectPath = owner;
        save.Target.Range!.SymbolId = WorkRange.Hash("M:Order.Save(Order)");
        other.Target.Range!.SymbolId = WorkRange.Hash("M:Order.Save(System.Int32)");
        var linked = Method(save.Label, 21, "Save(order);");
        linked.Target.ProjectPath = @"C:\app\Other.csproj";
        linked.Target.Range!.SymbolId = save.Target.Range.SymbolId;
        var word = ScopeItem.From(new ComposerPrefillFile { FullPath = @"C:\app\Use.cs", Kind = "range",
            Range = new WorkRange { StartLine = 1, EndLine = 1, EndColumn = 4, Label = "Save" } });
        var origin = word.Resolved(ScopeItem.SymbolKey(owner.ToUpperInvariant(), save.Target.Range.SymbolId), new ScopeCapabilities(false, true, true, false, false));
        tree.Reset();
        tree.Display(new[] { save, other, linked }, "", null, false, true, exclude: new HashSet<string> { origin.RelationKey });
        tree.SelectResults();
        Check(tree.CheckCount == 2 && !tree.IsChecked(save) && tree.IsChecked(other) && tree.IsChecked(linked),
            "A call cycle returned to its word origin or suppressed a different overload or linked owner");
        Check(origin.SemanticRelations!.Value.Supports(ScopeRelation.Callers) && !origin.SemanticRelations.Value.Supports(ScopeRelation.Bases) &&
            word.SemanticRelations == null, "Resolving a use site exposed type relations or changed another lookup's source");
        var parameter = ScopeCapabilities.FromKind("roslyn.Parameter");
        var type = ScopeCapabilities.FromKind("roslyn.Class");
        Check(!parameter.Supports(ScopeRelation.Callers) && !parameter.Supports(ScopeRelation.Callees) &&
            parameter.Supports(ScopeRelation.References) && !type.Supports(ScopeRelation.Callers) && type.Supports(ScopeRelation.Derived),
            "Restored parameter or class exposed unsupported related-code commands");
        var scanned = ScopeItem.From(new ComposerPrefillFile { FullPath = @"C:\app\entry.py", Kind = "symbol",
            Range = new WorkRange { StartLine = 1, EndLine = 3, EndColumn = 12, SymbolKind = "scanner.Member",
                NameLine = 1, NameColumn = 4, NameLength = 6, Label = "create" } });
        Check(scanned.IsEstimated && scanned.NameRange is { StartLine: 1, StartColumn: 4, EndLine: 1, EndColumn: 10 },
            "Reopening an estimated declaration lost its warning or navigation position");
        Console.WriteLine("PASS: real WPF outline, filtered multiselect, accessible rows, uncheck and stale declaration refresh.");
        return tree;

        static CheckBox FindCheck(DependencyObject parent)
        {
            var pending = new Queue<DependencyObject>();
            pending.Enqueue(parent);
            while (pending.Count > 0)
            {
                var node = pending.Dequeue();
                if (node is CheckBox box) return box;
                for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++) pending.Enqueue(VisualTreeHelper.GetChild(node, i));
            }
            throw new Exception("No checkable control in the declaration row");
        }
    }

    private static void ScopeSelections()
    {
        static ComposerPrefillFile Part(string project, int start, int end) => new ComposerPrefillFile
        {
            FullPath = @"C:\app\Order.cs", ProjectPath = project, Kind = "symbol",
            Range = new WorkRange { StartLine = start, StartColumn = 4, EndLine = end, EndColumn = 0, Label = "Save(Order)" },
        };
        const string pairs = "한\U00020000\r\n글";
        Check(!ScopeSpan.SplitsPair(pairs[0], pairs[1]) && ScopeSpan.SplitsPair(pairs[1], pairs[2]) &&
            !ScopeSpan.SplitsPair(pairs[2], pairs[3]) && ScopeSpan.SplitsPair(pairs[3], pairs[4]) &&
            !ScopeSpan.SplitsPair(pairs[4], pairs[5]), "Edit and context edges may split neither a supplementary character nor CRLF");
        const string app = @"C:\app\App.csproj";
        var first = Part(app, 1, 3);
        var overload = Part(app, 4, 8);
        var linked = Part(@"C:\app\Other.csproj", 1, 3);
        var current = ScopeItem.From(first);
        current.Children.Add(ScopeItem.From(overload));
        var parts = new ScopeItem(first, "Order") { AllDeclarations = new[] { first, overload } };
        var alone = ScopeSpan.Expand(new[] { current });
        Check(alone.Count == 1 && alone[0] == first, "Choosing the current declaration included its children or other parts");
        var multiple = ScopeSpan.Expand(new[] { ScopeItem.From(linked), current, parts, ScopeItem.From(Part(app.ToUpperInvariant(), 1, 3)) });
        Check(multiple.Count == 3 && multiple[0] == linked && multiple[1] == first && multiple[2] == overload,
            "Choosing all parts lost a linked project, duplicated a part or reordered the targets");
        var file = new ComposerPrefillFile { FullPath = @"C:\app\Tests.cs", ProjectPath = app };
        var batch = ScopeSpan.Expand(new[] { current, ScopeItem.From(file), parts }, detached: true);
        var code = new CodeReference { Text = "Save(x)" };
        var selection = new ComposerPrefillPayload
        {
            Files = new List<ComposerPrefillFile> { file },
            CodeReferences = new List<CodeReference> { code, new CodeReference { Text = "Save(y)" } },
            ReferenceOrder = ScopeSpan.ReferenceOrder(batch),
        };
        var justFile = new ComposerPrefillPayload { Files = new List<ComposerPrefillFile> { file } };
        var justCode = new ComposerPrefillPayload { CodeReferences = new List<CodeReference> { code } };
        var combined = ScopeSpan.CombineReferences(ScopeSpan.CombineReferences(justFile, justCode), selection);
        Check(combined.ReferenceOrder == "fccfc" && combined.CodeReferences!.Select(snapshot => snapshot.Text).SequenceEqual(new[] { "Save(x)", "Save(x)", "Save(y)" })
            && combined.Files!.Count == 2 && justFile.Files.Count == 1 && justCode.CodeReferences.Count == 1,
            "Combining picker visits or expanding partial declarations changed reference order or the original question.");
        PompLanguage.Choice = PompUiLanguage.Korean;
        Check(ScopeSpan.Describe(new[] { current }).EndsWith("2–3행"), "A selection ending at column zero highlights an extra line");
        PompLanguage.Choice = PompUiLanguage.English;
        Check(ScopeSpan.Describe(new[] { current, parts }).Contains("1 more"), "The prompt hid a multi-target selection");
        PompLanguage.Choice = PompUiLanguage.Auto;
        Console.WriteLine("PASS: partial declarations, overloads, linked projects, deduplication and exclusive line boundaries.");
    }
}
