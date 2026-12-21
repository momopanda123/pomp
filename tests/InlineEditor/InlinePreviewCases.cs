using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using Pomp.Tools;
using Pomp.Ui;
using Pomp.VisualStudio.Adapters;
using Pomp.VisualStudio.Editor;

internal static class InlinePreviewCases
{
    internal static void Run()
    {
        var quota = ScopeSpan.SelectionQuota(new[] { 5000, 10, 11 }, 2000);
        if (quota.Limit != 1979 || quota.Extra != 0)
            throw new Exception("Short trailing selections caused premature truncation of an earlier selection.");

        static ScopeItem Symbol(string project, int line) => ScopeItem.From(new ComposerPrefillFile
        {
            Kind = "symbol", FullPath = @"C:\app\Shared.cs", ProjectPath = project,
            Range = new WorkRange { StartLine = line, EndLine = line + 1, Label = "Read()" },
        });
        var first = Symbol("App.csproj", 2);
        var files = ScopeSpan.OutlineFiles(new[] { first, Symbol("App.csproj", 5), Symbol("Other.csproj", 2) });
        if (files.Count != 2 || files[0].Kind != null || files[0].Range != null || files[0].ProjectPath != "App.csproj" ||
            files[1].ProjectPath != "Other.csproj" || first.Target.Range == null)
            throw new Exception("Outline grouped a linked file under a selected symbol or mutated the original selection.");

        if (!ScopeSpan.SameDocument("C:/app/Shared.cs", first.Target.FullPath) ||
            ScopeSpan.SameDocument("C:/other/Shared.cs", first.Target.FullPath) ||
            ScopeSpan.SameDocument("Shared.cs", first.Target.FullPath))
            throw new Exception("Inline edit lost the document identity across separator styles.");

        if (!ScopeSpan.SameDocument(@"\\server\share\app\Shared.cs", @"//SERVER/share/app\shared.cs") ||
            ScopeSpan.SameDocument(@"\\server\share\app\Shared.cs", "//server/other/app/Shared.cs"))
            throw new Exception("Inline edit lost the UNC share identity across separator styles.");

        var second = Symbol("Other.csproj", 2);
        first.Detail = "A.Read()";
        second.Detail = "B.Read()";
        var names = ScopeSpan.Describe(new[] { first, second });
        var partial = Symbol("App.csproj", 12);
        partial.AllDeclarations = new[] { partial.Target, new ComposerPrefillFile { FullPath = @"C:\app\Other.cs" } };
        var tip = ScopeSpan.ToolTip(new[] { first, second, partial }, new List<string> { "Reference.cs:1" });
        if (!names.Contains("A.Read()") || !names.Contains("B.Read()") || !tip.Contains("App.csproj") ||
            !tip.Contains("Other.csproj") || !tip.Contains("Other.cs") || !tip.Contains("Reference.cs:1"))
            throw new Exception("The prompt hid a colliding owner, linked project, partial declaration or reference.");

        var automatic = Symbol("App.csproj", 2);
        automatic.AutomaticallySelected = true;
        var block = ScopeItem.From(new ComposerPrefillFile { Kind = "range", FullPath = first.Target.FullPath,
            Range = new WorkRange { StartLine = 2, StartColumn = 6, EndLine = 2, EndColumn = 9, Label = "Block" } });
        var file = ScopeItem.From(new ComposerPrefillFile { FullPath = first.Target.FullPath });
        var candidates = new[] { block, first, file };
        var merged = ScopeSpan.MergeCurrent(new[] { automatic }, candidates, _ => true);
        var missing = ScopeSpan.MergeCurrent(new[] { automatic }, new[] { block, file }, _ => true);
        if (!merged.SequenceEqual(candidates) || !missing.SequenceEqual(new[] { block, automatic, file }))
            throw new Exception("An inferred member displaced a narrower scope or was duplicated.");
        var autoLine = ScopeItem.From(new ComposerPrefillFile { Kind = "range", FullPath = first.Target.FullPath,
            Range = new WorkRange { StartLine = 2, StartColumn = 4, EndLine = 2, EndColumn = 12, Label = "Current line" } });
        autoLine.AutomaticallySelected = true;
        var mergedLine = ScopeSpan.MergeCurrent(new[] { autoLine }, new[] { block, file }, _ => true);
        if (!mergedLine.SequenceEqual(new[] { block, autoLine, file }))
            throw new Exception("An inferred current line displaced a narrower scope.");
        CheckExtendedSelection(automatic, merged);

        var references = ScopeSpan.Expand(new[] { first }, detached: true);
        references[0].Range = new WorkRange { StartLine = 35, EndLine = 36 };
        if (first.Target.Range.StartLine != 2)
            throw new Exception("Resolving a reference moved the primary question's target.");

        const string sql = "-- remove\r\nkeep\r\n끝\U00020000: abc, xyz";
        var preview = Diff(sql,
            new PlannedChange(0, sql.IndexOf("keep", StringComparison.Ordinal), "SELECT 1;\r\nSELECT 2;\r\n"),
            new PlannedChange(sql.IndexOf("abc", StringComparison.Ordinal), 3, "A"),
            new PlannedChange(sql.IndexOf("xyz", StringComparison.Ordinal), 3, "X"));
        if (preview != "@@ -1,1 +1,2 @@ [1:1,2:1)\n--- remove\n+SELECT 1;\n+SELECT 2;\n" +
            "@@ -3,1 +4,1 @@ [3:6,3:9) [3:11,3:14)\n-끝\U00020000: abc, xyz\n\\ No newline at end of file\n" +
            "+끝\U00020000: A, X\n\\ No newline at end of file\n")
            throw new Exception("Preview lost a SQL deletion, included a gap, or misnumbered the two same-line replacements: " + preview);

        const string body = "a\nb\nc\nd\n";
        var narrow = Diff(body, new PlannedChange(0, body.Length, "a\nc\nd\ne\n"));
        if (narrow != "@@ -2,1 +1,0 @@ [1:1,5:1)\n-b\n@@ -4,0 +4,1 @@ [1:1,5:1)\n+e\n")
            throw new Exception("Unchanged lines were presented as replacements, or an insertion/deletion used the wrong offset: " + narrow);

        var insert = Diff("a\n", new PlannedChange(2, 0, "@@ header"));
        if (insert != "@@ -1,0 +2,1 @@ [2:1,2:1)\n+@@ header\n\\ No newline at end of file\n")
            throw new Exception("A caret insertion fabricated a deletion or let replacement text escape its hunk: " + insert);

        CheckCursorAutoSelection();
    }

    private static void CheckCursorAutoSelection()
    {
        const string code =
            "namespace App.Core\n" +
            "{\n" +
            "    \n" +
            "    [System.Serializable]\n" +
            "    public class Service : System.IDisposable\n" +
            "    {\n" +
            "        private const int Limit = 10;\n" +
            "        private readonly int _count = 1;\n" +
            "        private int _a = 1, _b = 2;\n" +
            "        public event System.Action Changed;\n" +
            "        public int Value\n" +
            "        {\n" +
            "            get { return _count; }\n" +
            "        }\n" +
            "\n" +
            "        public void Run<T>(int count, int[] items)\n" +
            "        {\n" +
            "            int local = count + 1;\n" +
            "            foreach (var item in items)\n" +
            "            {\n" +
            "                System.Console.WriteLine(item);\n" +
            "            }\n" +
            "            int LocalFn() => local;\n" +
            "            System.Console.WriteLine(LocalFn());\n" +
            "        }\n" +
            "        public void Dispose() { }\n" +
            "    }\n" +
            "    public struct Point { public int X; }\n" +
            "    public interface IWorker { }\n" +
            "    public record Item(string Name);\n" +
            "    public enum Kind { Alpha, Beta }\n" +
            "    public delegate void Handler(int code);\n" +
            "}\n";
        var source = SourceText.From(code);
        var tree = CSharpSyntaxTree.ParseText(source);
        var compilation = CSharpCompilation.Create("CursorAuto", new[] { tree },
            new[] { MetadataReference.CreateFromFile(typeof(object).Assembly.Location) });
        var model = compilation.GetSemanticModel(tree);
        var root = tree.GetRoot();
        ScopeDeclarations.Entry? PickAt(string snippet, int offset = 0)
        {
            var index = code.IndexOf(snippet, StringComparison.Ordinal);
            if (index < 0) throw new Exception("Missing test snippet: " + snippet);
            return ScopeDeclarations.AutomaticRoslyn(root, model, source, index + offset, CancellationToken.None);
        }

        if (PickAt("namespace App.Core") is not { Automatic: true, Symbol: INamespaceSymbol { Name: "Core" } })
            throw new Exception("Caret on namespace header must select the namespace.");
        if (PickAt("{\n    \n", 5) != null)
            throw new Exception("Caret on a blank line inside a namespace must not select the namespace.");

        foreach (var header in new[] { "[System.Serializable]", "public class Service", "Service : System.IDisposable", "System.IDisposable" })
            if (PickAt(header) is not { Automatic: true, Symbol: INamedTypeSymbol { Name: "Service" } })
                throw new Exception("Caret on class header must select the class: " + header);
        if (PickAt("        }\n\n        public void Run", 10) != null ||
            PickAt("    }\n    public struct Point", 4) != null)
            throw new Exception("Caret on a blank line or closing brace inside a class body must not select the whole class.");

        if (PickAt("public struct Point") is not { Symbol: INamedTypeSymbol { Name: "Point" } } ||
            PickAt("public interface IWorker") is not { Symbol: INamedTypeSymbol { Name: "IWorker" } } ||
            PickAt("public record Item") is not { Symbol: INamedTypeSymbol { Name: "Item" } } ||
            PickAt("public enum Kind") is not { Symbol: INamedTypeSymbol { Name: "Kind" } } ||
            PickAt("public delegate void Handler") is not { Symbol: INamedTypeSymbol { Name: "Handler" } })
            throw new Exception("Caret on type header must select struct/interface/record/enum/delegate.");

        var constant = PickAt("private const int Limit = 10;");
        if (constant is not { Symbol: IFieldSymbol { Name: "Limit", IsConst: true } } ||
            source.ToString(constant.Span) != "private const int Limit = 10;")
            throw new Exception("Caret on constant declaration must select the full constant declaration.");
        var field = PickAt("private readonly int _count = 1;");
        if (field is not { Symbol: IFieldSymbol { Name: "_count" } } ||
            source.ToString(field.Span) != "private readonly int _count = 1;")
            throw new Exception("Caret on field declaration must select the full field declaration.");
        var multiA = PickAt("_a = 1");
        var multiB = PickAt("_b = 2");
        if (multiA is not { Symbol: IFieldSymbol { Name: "_a" } } || source.ToString(multiA.Span) != "_a = 1" ||
            multiB is not { Symbol: IFieldSymbol { Name: "_b" } } || source.ToString(multiB.Span) != "_b = 2")
            throw new Exception("Multi-declarator field selection must keep each declarator isolated.");
        var ev = PickAt("public event System.Action Changed;");
        if (ev is not { Symbol: IEventSymbol { Name: "Changed" } } ||
            source.ToString(ev.Span) != "public event System.Action Changed;")
            throw new Exception("Caret on event declaration must select the full event declaration.");

        if (PickAt("public int Value") is not { Symbol: IPropertySymbol { Name: "Value" } })
            throw new Exception("Caret on property header must select the property.");
        var getter = PickAt("return _count;");
        if (getter is not { Symbol: IMethodSymbol { MethodKind: MethodKind.PropertyGet } } ||
            source.ToString(getter.Span) != "get { return _count; }")
            throw new Exception("Caret inside property accessor must select the accessor.");

        if (PickAt("<T>", 1) is not { Symbol: ITypeParameterSymbol { Name: "T" } })
            throw new Exception("Caret on type parameter must select the type parameter.");
        var param = PickAt("int count");
        if (param is not { Symbol: IParameterSymbol { Name: "count" } } || source.ToString(param.Span) != "int count")
            throw new Exception("Caret on parameter must select the parameter.");

        var local = PickAt("int local = count + 1;");
        if (local is not { Symbol: ILocalSymbol { Name: "local" } } ||
            source.ToString(local.Span) != "int local = count + 1;")
            throw new Exception("Caret on local variable declaration must select the full local declaration.");
        var iter = PickAt("var item in items", 4);
        if (iter is not { Symbol: ILocalSymbol { Name: "item" } } || source.ToString(iter.Span) != "item")
            throw new Exception("Caret on foreach iteration variable must select that variable.");
        if (PickAt("System.Console.WriteLine(item);") is not { Symbol: IMethodSymbol { Name: "Run" } } ||
            PickAt("System.Console.WriteLine(LocalFn());") is not { Symbol: IMethodSymbol { Name: "Run" } } ||
            PickAt("public void Run") is not { Symbol: IMethodSymbol { Name: "Run" } })
            throw new Exception("Caret inside method body or on method header must select the enclosing method.");
        if (PickAt("LocalFn() => local") is not { Symbol: IMethodSymbol { Name: "LocalFn", MethodKind: MethodKind.LocalFunction } })
            throw new Exception("Caret on local function must select the local function.");

        const string fileScoped = "namespace File.Scoped;\n\nclass Box { }\n";
        var fsSource = SourceText.From(fileScoped);
        var fsTree = CSharpSyntaxTree.ParseText(fsSource);
        var fsModel = CSharpCompilation.Create("FileScoped", new[] { fsTree },
            new[] { MetadataReference.CreateFromFile(typeof(object).Assembly.Location) }).GetSemanticModel(fsTree);
        var fsRoot = fsTree.GetRoot();
        if (ScopeDeclarations.AutomaticRoslyn(fsRoot, fsModel, fsSource, 0, CancellationToken.None) is not { Symbol: INamespaceSymbol { Name: "Scoped" } })
            throw new Exception("Caret on file-scoped namespace header must select the namespace.");
        if (ScopeDeclarations.AutomaticRoslyn(fsRoot, fsModel, fsSource, fileScoped.IndexOf("\n\n", StringComparison.Ordinal) + 1, CancellationToken.None) != null)
            throw new Exception("Caret on blank line inside file-scoped namespace must not select the namespace.");

        const string scanned = "class Alpha\n{\n    void Work() { }\n\n}\n";
        var scannedSource = SourceText.From(scanned);
        var decls = SourceDeclarations.Find("Alpha.cs", scanned)!;
        var classPos = scanned.IndexOf("Alpha", StringComparison.Ordinal);
        var blankPos = scanned.IndexOf("\n\n}", StringComparison.Ordinal) + 1;
        var methodPos = scanned.IndexOf("Work", StringComparison.Ordinal);

        var headerEntries = new List<ScopeDeclarations.Entry>();
        ScopeDeclarations.Supplement(headerEntries, true, Array.Empty<SourceDeclaration>(), decls, scannedSource, scanned, classPos, CancellationToken.None);
        var onHeader = ScopeDeclarations.Innermost(scannedSource, headerEntries, classPos, membersOnly: true);
        if (onHeader == null || !onHeader.Label.Contains("Alpha"))
            throw new Exception("Scanner automatic mode did not pick class header.");

        var blankEntries = new List<ScopeDeclarations.Entry>();
        ScopeDeclarations.Supplement(blankEntries, true, Array.Empty<SourceDeclaration>(), decls, scannedSource, scanned, blankPos, CancellationToken.None);
        if (ScopeDeclarations.Innermost(scannedSource, blankEntries, blankPos, membersOnly: true) != null)
            throw new Exception("Scanner automatic mode expanded blank line inside class to enclosing class.");

        var memberEntries = new List<ScopeDeclarations.Entry>();
        ScopeDeclarations.Supplement(memberEntries, true, Array.Empty<SourceDeclaration>(), decls, scannedSource, scanned, methodPos, CancellationToken.None);
        var onMethod = ScopeDeclarations.Innermost(scannedSource, memberEntries, methodPos, membersOnly: true);
        if (onMethod == null || !onMethod.Label.Contains("Work"))
            throw new Exception("Scanner automatic mode did not pick member inside class.");

        var classSpan = new TextSpan(0, scanned.Length - 1);
        var className = new TextSpan(classPos, "Alpha".Length);
        if (!ScopeDeclarations.IsOnHeader(scannedSource, classSpan, className, 0) ||
            !ScopeDeclarations.IsOnHeader(scannedSource, classSpan, className, classPos) ||
            ScopeDeclarations.IsOnHeader(scannedSource, classSpan, className, blankPos))
            throw new Exception("IsOnHeader misclassified class header or body position.");
    }

    private static void CheckExtendedSelection(ScopeItem automatic, IReadOnlyList<ScopeItem> rows)
    {
        var tree = new ScopeTree(() => { }, _ => { }, _ => { }, (_, __) => { });
        tree.Reset(new[] { automatic });
        tree.Display(rows, "", null, false, false);
        using var presentation = new System.Windows.Interop.HwndSource(new System.Windows.Interop.HwndSourceParameters("Scope selection", 300, 180)
            { WindowStyle = unchecked((int)0x80000000) });
        presentation.RootVisual = tree;
        tree.Measure(new Size(300, 180));
        tree.Arrange(new Rect(0, 0, 300, 180));
        tree.UpdateLayout();
        var start = FindCheck(tree.ItemContainerGenerator.ContainerFromIndex(0))!;
        var end = FindCheck(tree.ItemContainerGenerator.ContainerFromIndex(1))!;
        if (start.IsChecked != false || end.IsChecked != true) throw new Exception("The inferred member was not checked at its original depth.");
        tree.CheckRow(start, ModifierKeys.None);
        // ToggleButton has already toggled the visual when Click reaches the tree.
        end.SetCurrentValue(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty, false);
        tree.CheckRow(end, ModifierKeys.Control | ModifierKeys.Shift);
        if (end.IsChecked != true || !tree.IsChecked(rows[1]) || !tree.IsChecked(rows[0]) || tree.CheckCount != 2)
            throw new Exception("Extending into a checked row desynchronized its checkbox.");
        presentation.RootVisual = null;

        static CheckBox? FindCheck(DependencyObject parent)
        {
            if (parent is CheckBox check) return check;
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
                if (FindCheck(VisualTreeHelper.GetChild(parent, i)) is { } child) return child;
            return null;
        }
    }

    private static string Diff(string text, params PlannedChange[] edits)
    {
        return InlineEditPreview.Create(edits, position =>
        {
            int line = 0, start = 0;
            for (var i = 0; i < position; i++) if (text[i] == '\n') { line++; start = i + 1; }
            var end = text.IndexOf('\n', position);
            return (line, start, end == -1 ? text.Length : end + 1);
        }, text.Substring, CancellationToken.None);
    }
}
