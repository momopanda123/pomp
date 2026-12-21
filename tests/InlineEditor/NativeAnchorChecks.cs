using System;
using System.Threading;
using Pomp.Ui;
using Pomp.VisualStudio.Commands;
using Pomp.VisualStudio.Editor;

internal static class NativeAnchorChecks
{
    internal static void Run()
    {
        var file = new ComposerPrefillFile { FullPath = @"C:\src\A.cs", ProjectPath = @"C:\src\A.csproj" };
        ScopeItem Method(int column, string id) => ScopeItem.From(new ComposerPrefillFile
        {
            FullPath = file.FullPath, ProjectPath = file.ProjectPath, Kind = "symbol",
            Range = new WorkRange { StartLine = 7, StartColumn = column, EndLine = 7, EndColumn = column + 16,
                NameLine = 7, NameColumn = column + 5, NameLength = 1, SymbolId = id, Label = "F" },
        });
        var type = new ScopeItem(file, "A");
        var first = Method(0, "F(int)");
        var second = Method(18, "F(bool)");
        var other = Method(18, "F(bool)");
        other.Target.ProjectPath = @"C:\src\Other.csproj";
        type.Children.AddRange(new[] { first, other, second });
        var outline = new[] { type };
        ScopeItem? At(int column, int end = -1) => new ScopeNativeAnchor(file, 7, column, end < 0 ? -1 : 7, end).Resolve(outline, CancellationToken.None);
        if (At(23) != second || At(0, 16) != first || At(18) != null || At(0, 34) != null)
            throw new Exception("Browser name and declaration extents must select only the requested overload and project.");
        // Code Definition provides a zero-based name point, not a declaration extent.
        var definition = new ComposerPrefillFile { FullPath = @"C:\SRC\a.cs", ProjectPath = @"C:\src\A.csproj" };
        var point = new ScopeNativeAnchor(definition, 7, 23);
        if (point.Resolve(outline, CancellationToken.None) != second)
            throw new Exception("A browser definition with different path casing missed its source declaration.");
        definition.FullPath = @"C:\src\B.cs";
        if (point.Resolve(outline, CancellationToken.None) != null)
            throw new Exception("A browser definition resolved to the same position in another document.");
        second.IsEstimated = true;
        if (At(23) != null) throw new Exception("An estimated declaration replaced missing native source information.");
        second.IsEstimated = false;
        type.Children.Add(Method(18, "F(string)"));
        if (At(23) != null) throw new Exception("Ambiguous native source picked the first of multiple different declarations.");
        try { new ScopeNativeAnchor(file, 7, 5).Resolve(outline, new CancellationToken(true)); }
        catch (OperationCanceledException) { return; }
        throw new Exception("Cancelled browser selection was accepted.");
    }
}
