using System;
using Pomp.Ui;
using Pomp.VisualStudio.Editor;

internal static class NativeProviderChecks
{
    internal static void Run()
    {
        const string definition = "IsDefinedBy";
        string? References(object? names) => ScopePeekProvider.Relationship(ScopeRelation.References, names, definition);
        if (References(null) != null || References(definition) != null ||
            References(new[] { "ProjectReferences", "TextReferences", "ReferencesPreview" }) != null)
            throw new Exception("An unadvertised reference provider was offered.");
        if (References("rEfErEnCeS") != "rEfErEnCeS" || References(new[] { definition, "IsReferencedBy" }) != "IsReferencedBy" ||
            ScopePeekProvider.Relationship(ScopeRelation.Definition, "References", definition) != null ||
            ScopePeekProvider.Relationship(ScopeRelation.Definition, new[] { "References", definition }, definition) != definition)
            throw new Exception("Definition and reference capabilities must be independent and preserve the provider's relationship ID.");

        var body = new WorkRange { StartLine = 2, StartColumn = 4, EndLine = 8, EndColumn = 5 };
        var name = new WorkRange { StartLine = 2, StartColumn = 9, EndLine = 2, EndColumn = 14 };
        var declaration = new ScopeItem(new ComposerPrefillFile { Kind = "symbol", Range = body }, "Build")
        {
            CodeElementKind = EnvDTE.vsCMElement.vsCMElementFunction,
            NameRange = name
        };
        if (!ScopePeekProvider.HasAnchor(declaration)) throw new Exception("A CodeModel name blocked an independent provider.");
        declaration.CodeElementKind = null;
        declaration.IsEstimated = true;
        if (!ScopePeekProvider.HasAnchor(declaration)) throw new Exception("A named estimate blocked a provider lookup.");
        declaration.NameRange = null;
        if (ScopePeekProvider.HasAnchor(declaration)) throw new Exception("A declaration body was used as a reference trigger.");

        var use = new WorkRange { StartLine = 5, StartColumn = 8, EndLine = 5, EndColumn = 13 };
        if (ScopePeekProvider.Usage(body, use) != use || ScopePeekProvider.Usage(null, use) != use ||
            ScopePeekProvider.Usage(body, null) != null || ScopePeekProvider.Usage(body, body) != null ||
            ScopePeekProvider.Usage(name, use) != null || ScopePeekProvider.Usage(use, name) != null)
            throw new Exception("Reference selection must keep the exact usage, not an enclosing body or an unrelated token.");
        var outside = new WorkRange { StartLine = 8, StartColumn = 4, EndLine = 8, EndColumn = 9 };
        var empty = new WorkRange { StartLine = 5, StartColumn = 8, EndLine = 5, EndColumn = 8 };
        if (ScopePeekProvider.Usage(body, outside) != null || ScopePeekProvider.Usage(body, empty) != null)
            throw new Exception("Invalid usage coordinates must not be expanded to a selectable reference.");
        Console.WriteLine("PASS: native definition/reference metadata, triggers and exact usage spans.");
    }
}
