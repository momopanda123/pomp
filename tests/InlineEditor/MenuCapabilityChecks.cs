using System;
using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.CodeAnalysis.Text;
using Pomp.VisualStudio.Editor;
using static Pomp.VisualStudio.Editor.ScopeRelation;

internal static class MenuCapabilityChecks
{
    internal static void Run()
    {
        var code = @"
interface IContract { void Apply(int value); }
sealed class Worker : IContract
{
    public void Apply(int count)
    {
        const int Fixed = 4;
        int local = count;
        System.Func<int, int> step = n => n + 1;
        Apply(local);
    }
    void Over(int x) { }
    void Over(bool x) { }
    void Broken() { Over(missing); }
}
static class Utility { }".Replace("\r\n", "\n");
        using var workspace = new AdhocWorkspace();
        AccessorCallers(workspace);
        foreach (var kind in new[] { "Ordinary", "Property", "Event", "PropertyGet", "PropertySet", "EventAdd", "EventRemove", "EventRaise", "UserDefinedOperator", "Conversion" })
            if (!ScopeCapabilities.FromKind("roslyn." + kind).Supports(Implementation))
                throw new Exception("Restoring a possible implementation lost the relation: " + kind);
        foreach (var kind in new[] { "Constructor", "StaticConstructor", "LocalFunction", "Parameter", "Field" })
            if (ScopeCapabilities.FromKind("roslyn." + kind).Supports(Implementation))
                throw new Exception("Restoring a non-overridable symbol exposed implementations: " + kind);
        var project = workspace.AddProject("Menu", LanguageNames.CSharp)
            .AddMetadataReference(MetadataReference.CreateFromFile(typeof(object).Assembly.Location));
        var document = project.AddDocument("Menu.cs", code);
        TextSpan At(string text, int offset = 0, int? length = null) => new TextSpan(code.IndexOf(text, StringComparison.Ordinal) + offset, length ?? text.Length);
        var ranges = new[]
        {
            At("IContract"), At("Worker"), At("Utility"), At("Apply(int value)", 0, 5), At("Apply(local)", 0, 5),
            At("int count"), At("count;", 0, 5), At("Fixed"), At("int local = count;"), At("n => n + 1"),
            At("Apply(local)"), At("count;\n        System"), At("Over(missing)", 0, 4), At("missing"),
        };
        var known = ScopeRelations.MenuSymbolsAsync(document, ranges, CancellationToken.None).GetAwaiter().GetResult();
        ScopeRelation[] Actions(params int[] indices) => ScopeRelations.MenuOptions(indices.Select(i => known[i]).ToArray(), text: false);
        void Expect(int index, params ScopeRelation[] expected)
        {
            var actual = Actions(index);
            if (!actual.SequenceEqual(expected))
                throw new Exception("Wrong Related Code choices for " + code.Substring(ranges[index].Start, ranges[index].Length) + ": " + string.Join(", ", actual));
        }
        Expect(0, Definition, References, Implementation, Bases, Derived, Tests, Impact);
        Expect(1, Definition, References, Bases, Tests, Impact);
        Expect(2, Definition, References, Tests, Impact);
        Expect(3, Definition, References, Implementation, Callers, Tests, Impact);
        Expect(4, Definition, References, Callers, Callees, Tests, Impact);
        foreach (int index in new[] { 5, 6, 7 }) Expect(index, Definition, References, Tests, Impact);
        Expect(8, Definition, References, Callees, Tests, Impact);
        Expect(9, Definition, References, Callees, Tests, Impact);
        Expect(10, Definition, References, Callers, Callees, Tests, Impact);
        foreach (int index in new[] { 11, 12, 13 }) Expect(index, Impact);
        if (!Actions(0, 4).SequenceEqual(new[] { Definition, References, Tests, Impact }) ||
            !Actions(3, 4).SequenceEqual(new[] { Definition, References, Callers, Tests, Impact }) ||
            !Actions(4, 11).SequenceEqual(new[] { Impact }))
            throw new Exception("Mixed selection offered an operation that cannot run on every exact range.");
        var empty = Array.Empty<ScopeCapabilities?>();
        if (!ScopeRelations.MenuOptions(empty, true, nativeReferences: true, testNames: true).SequenceEqual(new[] { References, Tests, Text, Impact }) ||
            !ScopeRelations.MenuOptions(empty, false, nativeDefinition: true).SequenceEqual(new[] { Definition, Impact }))
            throw new Exception("An independent native provider was lost or implied support for another operation.");
        var edited = document.WithText(SourceText.From(code.Replace("sealed class Worker", "public class Worker")));
        var updated = ScopeRelations.MenuSymbolsAsync(edited, new[] { ranges[1] }, CancellationToken.None).GetAwaiter().GetResult();
        if (updated[0]?.Derived != true || known[1]?.Derived != false)
            throw new Exception("A same-length editor change retained stale type modifiers.");
        const string shared = "partial class Shared { }";
        bool? CanDerive(string projectName, string otherPart)
        {
            var linked = workspace.AddProject(projectName, LanguageNames.CSharp)
                .AddMetadataReference(MetadataReference.CreateFromFile(typeof(object).Assembly.Location))
                .AddDocument("Owner.cs", otherPart).Project.AddDocument("Shared.cs", shared, filePath: @"C:\src\Shared.cs");
            var name = new TextSpan(shared.IndexOf("Shared", StringComparison.Ordinal), "Shared".Length);
            return ScopeRelations.MenuSymbolsAsync(linked, new[] { name }, CancellationToken.None).GetAwaiter().GetResult()[0]?.Derived;
        }
        if (CanDerive("Closed", "sealed partial class Shared { }") != false || CanDerive("Open", "partial class Shared { }") != true)
            throw new Exception("A linked file reused the other project's partial declaration.");
        try { ScopeRelations.MenuSymbolsAsync(document, ranges, new CancellationToken(true)).GetAwaiter().GetResult(); }
        catch (OperationCanceledException)
        {
            Console.WriteLine("PASS: Roslyn menu binding, mixed selections, independent provider capabilities, linked contexts, edits and cancellation.");
            return;
        }
        throw new Exception("A cancelled menu lookup returned capabilities.");
    }

    private static void AccessorCallers(AdhocWorkspace workspace)
    {
        const string code = @"
class Access
{
    public int P { get; set; }
    public int this[int i] { get => 0; set { } }
    public event System.Action Changed { add { } remove { } }
    private int storage;
    public ref int Ref => ref storage;
    int Read() => P;
    void Write() { P = 1; }
    void Compound() { P += 1; }
    void Increment() { P++; }
    void Decrement() { --P; }
    void Deconstruct() { (P, _) = (1, 2); }
    Access Init() => new Access { P = 1 };
    string Name() => nameof(P);
    int IndexRead() => this[0];
    void IndexWrite() { this[P] = 1; }
    void ThroughRef() { Ref = 1; }
    void PassRef() { Take(ref Ref); }
    void Take(ref int value) { }
    void Subscribe() { Changed += Increment; }
    void Unsubscribe() { Changed -= Increment; }
}";
        var document = workspace.AddProject("Calls", LanguageNames.CSharp)
            .AddMetadataReference(MetadataReference.CreateFromFile(typeof(object).Assembly.Location))
            .AddDocument("Access.cs", code);
        var model = document.GetSemanticModelAsync().GetAwaiter().GetResult()!;
        var root = model.SyntaxTree.GetRoot();
        var type = model.Compilation.GetTypeByMetadataName("Access")!;
        var property = (IPropertySymbol)type.GetMembers("P").Single();
        var indexer = type.GetMembers().OfType<IPropertySymbol>().Single(p => p.IsIndexer);
        var changed = (IEventSymbol)type.GetMembers("Changed").Single();
        Expect(property.GetMethod!, "Read", "Compound", "Increment", "Decrement", "IndexWrite");
        Expect(property.SetMethod!, "Write", "Compound", "Increment", "Decrement", "Deconstruct", "Init");
        Expect(property, "Read", "Write", "Compound", "Increment", "Decrement", "Deconstruct", "Init", "IndexWrite");
        Expect(indexer.GetMethod!, "IndexRead");
        Expect(indexer.SetMethod!, "IndexWrite");
        Expect(((IPropertySymbol)type.GetMembers("Ref").Single()).GetMethod!, "ThroughRef", "PassRef");
        Expect(changed.AddMethod!, "Subscribe");
        Expect(changed.RemoveMethod!, "Unsubscribe");
        Expect(changed, "Subscribe", "Unsubscribe");

        void Expect(ISymbol selected, params string[] names)
        {
            var search = ScopeRelations.AssociatedMember(selected);
            var kind = (selected as IMethodSymbol)?.MethodKind;
            var callers = SymbolFinder.FindCallersAsync(search, document.Project.Solution).GetAwaiter().GetResult();
            var results = callers.Where(c => c.IsDirect || SymbolEqualityComparer.Default.Equals(ScopeRelations.AssociatedMember(c.CalledSymbol), search))
                .SelectMany(c => c.Locations)
                .Where(site => SymbolEqualityComparer.Default.Equals(search, ScopeRelations.CalledAt(model, root, site.SourceSpan, kind, CancellationToken.None)))
                .Select(site => model.GetEnclosingSymbol(site.SourceSpan.Start)!.Name).Distinct().OrderBy(n => n).ToArray();
            if (!results.SequenceEqual(names.OrderBy(n => n)))
                throw new Exception($"Incorrect callers for {selected}: {string.Join(", ", results)}");
        }
    }
}
