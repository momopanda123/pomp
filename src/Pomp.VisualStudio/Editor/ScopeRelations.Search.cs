using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.CodeAnalysis.Text;
using Microsoft.VisualStudio.Threading;
using Pomp.Adapters;
using Pomp.Hosting;
using Pomp.Ui;

namespace Pomp.VisualStudio.Editor
{
    internal static partial class ScopeRelations
    {
        private sealed partial class Query
        {
            private IReadOnlyList<SolutionNode>? tree;

            private static bool IsTestMethod(IMethodSymbol method)
            {
                foreach (var attribute in method.GetAttributes())
                for (var type = attribute.AttributeClass; type != null && type.TypeKind != TypeKind.Error; type = type.BaseType)
                {
                    if (type.ToDisplayString() is "Xunit.FactAttribute" or "Xunit.TheoryAttribute"
                        or "Microsoft.VisualStudio.TestTools.UnitTesting.TestMethodAttribute"
                        or "NUnit.Framework.TestAttribute" or "NUnit.Framework.TestCaseAttribute"
                        or "NUnit.Framework.TestCaseSourceAttribute" or "NUnit.Framework.TheoryAttribute") return true;
                }
                return false;
            }

            private static bool TestName(string name) => name.StartsWith("test_", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("Test", StringComparison.Ordinal) || name.EndsWith("Test", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith("Tests", StringComparison.OrdinalIgnoreCase) || name.EndsWith("Spec", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith("Specs", StringComparison.OrdinalIgnoreCase);

            private static bool Mentions(string name, string term) => term.Length != 0 && name.IndexOf(term, StringComparison.OrdinalIgnoreCase) >= 0;

            private async Task TestsAsync(ScopeItem item, ISymbol? selected)
            {
                var target = item.Target;
                var stem = Path.GetFileNameWithoutExtension(target.FullPath);
                var candidate = PompLanguage.Pick("테스트 후보", "Test candidate");
                if (selected != null)
                {
                    await ReferencesAsync(selected, true).ConfigureAwait(false);
                    var type = selected.ContainingType?.Name ?? "";
                    var matches = await SymbolFinder.FindSourceDeclarationsAsync(solution!,
                        name => Mentions(name, selected.Name) || (TestName(name) && Mentions(name, type)),
                        SymbolFilter.Type | SymbolFilter.Member, token).ConfigureAwait(false);
                    foreach (var match in matches)
                    {
                        token.ThrowIfCancellationRequested();
                        if (SymbolCompare.Default.Equals(match, selected)) continue;
                        if (match is INamedTypeSymbol && TestName(match.Name) || match is IMethodSymbol method &&
                            (TestName(method.Name) || TestName(method.ContainingType.Name) || IsTestMethod(method)))
                            await DeclarationsAsync(match, estimated: true, category: candidate).ConfigureAwait(false);
                    }
                    return;
                }

                // A dependency relates projects, not every test in one to each symbol in the other.
                // Keep that evidence distinct from a reference in an attributed test above.
                var projects = new HashSet<ProjectId>();
                var dependencies = new HashSet<ProjectId>();
                if (solution != null && target.Kind is "project" or "solution")
                {
                    foreach (var project in solution.Projects)
                    {
                        if (target.Kind == "project" && !Same(project.FilePath, target.FullPath)) continue;
                        projects.Add(project.Id);
                        if (target.Kind == "project") dependencies.UnionWith(solution.GetProjectDependencyGraph().GetProjectsThatDirectlyDependOnThisProject(project.Id));
                    }
                    foreach (var project in solution.Projects)
                    {
                        if (!project.SupportsCompilation || !projects.Contains(project.Id) && !dependencies.Contains(project.Id)) continue;
                        var compilation = await project.GetCompilationAsync(token).ConfigureAwait(false);
                        if (compilation == null) { incomplete = true; continue; }
                        foreach (var method in TestMethods(compilation.Assembly.GlobalNamespace))
                        {
                            bool dependent = !projects.Contains(project.Id);
                            await DeclarationsAsync(method, estimated: dependent, category: dependent
                                ? PompLanguage.Pick("참조 프로젝트의 테스트", "Test in referencing project") : PompLanguage.Pick("테스트", "Test")).ConfigureAwait(false);
                        }
                    }
                }

                if (target.Range != null)
                {
                    var source = await ReadAsync(target.FullPath).ConfigureAwait(false);
                    var declaration = Span(source, target.Range);
                    var name = item.NameRange == null ? declaration : Span(source, item.NameRange);
                    if (!declaration.Contains(name)) throw Reselect();
                    if (name.Length <= 512 && (item.NameRange != null || target.Kind == "range")) stem = source.ToString(name);
                }
                var identified = new HashSet<string>(results.Select(r => r.Target.FullPath + "\n" + r.Target.ProjectPath), StringComparer.OrdinalIgnoreCase);
                await LoadTreeAsync().ConfigureAwait(false);
                foreach (var (path, project) in Files(tree!, null))
                {
                    var filename = Path.GetFileNameWithoutExtension(path);
                    var projectName = project == null ? "" : Path.GetFileNameWithoutExtension(project);
                    if (!TestName(filename) && !TestName(projectName)) continue;
                    bool inScope = target.Kind == "solution" || target.Kind == "project" && Same(project, target.FullPath)
                        || target.Kind == "folder" && path.StartsWith(target.FullPath.TrimEnd('\\', '/') + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
                    if (!inScope && !Mentions(filename, stem) && !Mentions(projectName, stem)) continue;
                    if (identified.Contains(path + "\n" + project)) continue;
                    if (!Accessible(path, project, out var safe)) continue;
                    Add(new ScopeItem(FileTarget(safe, project), Path.GetFileName(safe), candidate) { IsEstimated = true, Detail = safe });
                }
            }

            private IEnumerable<IMethodSymbol> TestMethods(INamespaceOrTypeSymbol container)
            {
                foreach (var member in container.GetMembers())
                {
                    token.ThrowIfCancellationRequested();
                    if (member is IMethodSymbol method && !method.IsImplicitlyDeclared && IsTestMethod(method)) yield return method;
                    if (member is INamespaceOrTypeSymbol nested)
                        foreach (var test in TestMethods(nested)) yield return test;
                }
            }

            // Only the explicit Text command calls this. A successful semantic lookup with zero results stays empty.
            private async Task TextAsync(ScopeItem item, string path)
            {
                var source = await ReadAsync(path).ConfigureAwait(false);
                var span = Span(source, item.Target.Range);
                var term = item.NameRange == null ? span : Span(source, item.NameRange);
                if (!span.Contains(term)) throw Reselect();
                if (term.Length > 512 || source.Lines.GetLineFromPosition(term.Start).LineNumber != source.Lines.GetLineFromPosition(term.End).LineNumber)
                    throw new InvalidOperationException(PompLanguage.Pick("검색할 단어를 선택하세요.", "Select a word to search for."));
                var needle = source.ToString(term);
                if (string.IsNullOrWhiteSpace(needle)) throw Reselect();
                await LoadTreeAsync().ConfigureAwait(false);
                var category = PompLanguage.Pick("텍스트 일치", "Text match");
                int files = 0;
                long characters = 0;
                bool included = false;
                foreach (var (file, project) in Files(tree!, null))
                {
                    if (!Accessible(file, project, out var safe)) continue;
                    if (++files > 5000 || characters >= 32_000_000) throw TooMany();
                    var self = Same(path, safe);
                    if (self && (item.Target.ProjectPath == null || Same(item.Target.ProjectPath, project))) included = true;
                    var text = self ? source : await TryReadAsync(safe).ConfigureAwait(false);
                    if (text == null) continue;
                    characters += text.Length;
                    FindText(safe, project, text);
                }
                if (!included) FindText(path, item.Target.ProjectPath, source);

                void FindText(string file, string? project, SourceText text)
                {
                    var contents = text.ToString();
                    if (contents.IndexOf('\0') >= 0) return;
                    for (int index = 0; (index = contents.IndexOf(needle, index, StringComparison.Ordinal)) >= 0; index += needle.Length)
                        Add(LocationItem(file, project, text, new TextSpan(index, needle.Length), needle, category, estimated: true));
                }
            }

            private async Task<SourceText?> TryReadAsync(string safe)
            {
                try { return await ReadAsync(safe).ConfigureAwait(false); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    token.ThrowIfCancellationRequested();
                    incomplete = true;
                    return null;
                }
            }

            private async Task<SourceText> ReadAsync(string safe)
            {
                token.ThrowIfCancellationRequested();
                if (!chat.IsSelected(services)) throw new OperationCanceledException();
                var text = await chat.Session.ReadWorkTargetBufferAsync(guard.Root, safe, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                return SourceText.From(text);
            }

            private async Task LoadTreeAsync()
            {
                token.ThrowIfCancellationRequested();
                tree ??= await services.Adapters.Solution.QueryAsync(new SolutionQuery { Depth = 64, MaxResults = 50000 }, token).ConfigureAwait(false);
                await TaskScheduler.Default;
            }

            private IEnumerable<(string Path, string? Project)> Files(IReadOnlyList<SolutionNode> nodes, string? project)
            {
                foreach (var node in nodes)
                {
                    token.ThrowIfCancellationRequested();
                    if (node.IsPartial) incomplete = true;
                    if (node.Kind == "file" && !string.IsNullOrEmpty(node.Path)) yield return (node.Path!, project);
                    if (node.Children == null) continue;
                    foreach (var child in Files(node.Children, node.Kind == "project" ? node.Path : project)) yield return child;
                }
            }

            private static bool Same(string? left, string? right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
        }
    }
}
