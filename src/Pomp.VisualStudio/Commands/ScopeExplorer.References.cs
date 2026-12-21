using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;
using EnvDTE;
using Microsoft.CodeAnalysis.Text;
using Microsoft.VisualStudio.ComponentModelHost;
using Microsoft.VisualStudio.LanguageServices;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Threading;
using Pomp.Tools;
using Pomp.Ui;
using Pomp.VisualStudio.Composition;
using Pomp.VisualStudio.Editor;
using DTE2 = EnvDTE80.DTE2;
using Task = System.Threading.Tasks.Task;

namespace Pomp.VisualStudio.Commands
{
    internal static partial class ScopeExplorer
    {
        private static bool IsReference(ProjectItem node)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var itemType = Property(node, "ItemType");
            return Is(itemType, "PackageReference") || Is(itemType, "ProjectReference")
                || node.Object is VSLangProj.Reference { SourceProject: not null };
        }

        private static ComposerPrefillFile? ProjectReference(VSLangProj.Reference reference)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            return FileCommandSelection.Create(ProjectPath(reference.SourceProject), "project");
        }

        private static ComposerPrefillFile? ReferenceTarget(ProjectItem node)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var type = Property(node, "ItemType");
            if (Is(type, "PackageReference"))
            {
                var id = Property(node, "Identity") ?? Property(node, "PackageId") ?? Property(node, "Include");
                var path = ProjectPath(node.ContainingProject);
                var services = PompServices.Current;
                var location = Location();
                if (string.IsNullOrWhiteSpace(id) || path == null || services == null || location == null) return null;
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                try
                {
                    var token = timeout.Token;
                    var chat = new EditorChatSelection(services.ActiveSession);
                    var package = services.JoinableTaskFactory.Run(() =>
                        PackageAsync(services, chat, location.RootDirectory, path, id!, token).WithCancellation(token));
                    return chat.IsSelected(services) ? package : null;
                }
                catch (OperationCanceledException) when (timeout.IsCancellationRequested) { return null; }
                catch (XmlException) { return null; }
            }
            if (Is(type, "ProjectReference"))
            {
                // Some project systems supply the MSBuild metadata rather than a Reference.
                // Verify it against this project's actual edges, never by display/assembly name.
                var owner = node.ContainingProject;
                var source = ProjectPath(owner);
                var path = Property(node, "FullPath") ?? Property(node, "Identity");
                if (source != null && !string.IsNullOrWhiteSpace(path))
                {
                    var target = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(source)!, path!));
                    var dependency = owner.DTE.Solution.SolutionBuild.BuildDependencies.Item(owner.UniqueName);
                    if (dependency.RequiredProjects is Array projects)
                        foreach (Project project in projects)
                            if (Is(ProjectPath(project), target)) return FileCommandSelection.Create(target, "project");
                }
            }
            return node.Object is VSLangProj.Reference reference ? ProjectReference(reference) : null;
        }

        // Only a unique, literal declaration with the version reported by NuGet can be
        // represented as a range. No inference from captions, DLLs or the project directory.
        private static async Task<ComposerPrefillFile?> PackageAsync(PompServices services, EditorChatSelection chat, string root, string project,
            string id, CancellationToken token)
        {
            await TaskScheduler.Default;
            token.ThrowIfCancellationRequested();
            if (!new PathGuard(root).TryResolve(project, out var path, out _) || new FileInfo(path).Length > 2000000) return null;
            var installed = await services.Adapters.Solution.ListPackagesAsync(path, token).ConfigureAwait(false);
            string? version = null;
            foreach (var package in installed)
            {
                if (!Is(package.Id, id)) continue;
                if (version != null) return null;
                version = package.Version;
            }
            if (string.IsNullOrWhiteSpace(version)) return null;
            token.ThrowIfCancellationRequested();
            if (!chat.IsSelected(services)) return null;
            var text = await chat.Session.ReadWorkTargetBufferAsync(root, path, token).ConfigureAwait(false);
            if (text.Length > 500000) return null;
            var range = PackageRange(text, id, version!, token);
            return range == null ? null : new ComposerPrefillFile
            {
                FullPath = path, Path = path, ProjectPath = path, Kind = "range", Range = range
            };
        }

        private static WorkRange? PackageRange(string text, string id, string version, CancellationToken token)
        {
            using var input = new StringReader(text);
            using var reader = XmlReader.Create(input, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            WorkRange? found = null;
            var itemGroup = false;
            SourceText? source = null;
            while (reader.Read())
            {
                token.ThrowIfCancellationRequested();
                if (reader.NodeType != XmlNodeType.Element) continue;
                if (reader.Depth == 0 && reader.LocalName != "Project") return null;
                if (reader.Depth == 1) itemGroup = reader.LocalName == "ItemGroup";
                if (!itemGroup || reader.Depth != 2 || reader.LocalName != "PackageReference"
                    || !Is(reader.GetAttribute("Include"), id)) continue;
                var info = (IXmlLineInfo)reader;
                source ??= SourceText.From(text);
                var start = source.Lines[info.LineNumber - 1].Start + info.LinePosition - 2;
                if (start < 0 || start >= text.Length || text[start] != '<') return null;
                XElement element;
                using (var subtree = reader.ReadSubtree()) element = XElement.Load(subtree);
                var declared = (string?)element.Attribute("VersionOverride") ?? (string?)element.Element(element.Name.Namespace + "VersionOverride")
                    ?? (string?)element.Attribute("Version") ?? (string?)element.Element(element.Name.Namespace + "Version");
                if (!Is(declared, version)) continue;
                if (found != null) return null;
                // ReadSubtree leaves us on the closing tag (or the self-closing start
                // tag). Keep the original quotes, whitespace and CRLFs in the hash.
                var end = source.Lines[info.LineNumber - 1].Start + info.LinePosition - 1;
                for (; end < text.Length && text[end] != '>'; end++)
                {
                    if (text[end] != '"' && text[end] != '\'') continue;
                    end = text.IndexOf(text[end], end + 1);
                    if (end < 0) return null;
                }
                if (end >= text.Length) return null;
                var span = TextSpan.FromBounds(start, end + 1);
                var lines = source.Lines.GetLinePositionSpan(span);
                found = new WorkRange
                {
                    Label = "PackageReference " + id + " " + version,
                    StartLine = lines.Start.Line, StartColumn = lines.Start.Character,
                    EndLine = lines.End.Line, EndColumn = lines.End.Character,
                    Fingerprint = WorkRange.Hash(text, span.Start, span.Length)
                };
            }
            return found;
        }

        internal static async Task<IReadOnlyList<ScopeItem>> DependenciesAsync(DTE2 dte, IReadOnlyList<ScopeItem> basis,
            bool incoming, CancellationToken token, Action<string>? notice = null)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(token);
            var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in basis)
                if (item.Target.Kind == "project") roots.Add(item.Target.FullPath);
            if (roots.Count == 0) return Array.Empty<ScopeItem>();

            // BuildDependencies is the solution's direct graph (including explicit
            // solution dependencies). Do not follow a second edge on this request.
            var paths = new List<string>();
            var seen = new HashSet<string>(roots, StringComparer.OrdinalIgnoreCase);
            var components = Package.GetGlobalService(typeof(SComponentModel)) as IComponentModel;
            var solution = components?.GetService<VisualStudioWorkspace>()?.CurrentSolution;
            Exception? unavailable = null;
            try
            {
                var dependencies = dte.Solution.SolutionBuild.BuildDependencies;
                var count = dependencies.Count;
                for (var i = 1; i <= count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    if ((i & 31) == 0) await Task.Yield();
                    try
                    {
                        var dependency = dependencies.Item(i);
                        var source = ProjectPath(dependency.Project);
                        if (source == null || (incoming ? roots.Contains(source) : !roots.Contains(source))
                            || dependency.RequiredProjects is not Array required) continue;
                        foreach (Project project in required)
                        {
                            token.ThrowIfCancellationRequested();
                            var target = ProjectPath(project);
                            if (target == null || (incoming && !roots.Contains(target))) continue;
                            var path = incoming ? source : target;
                            if (seen.Add(path)) paths.Add(path);
                            if (incoming) break;
                        }
                    }
                    catch (Exception ex) when (Unavailable(ex)) { unavailable ??= ex; }
                }
            }
            catch (Exception ex) when (Unavailable(ex)) { unavailable = ex; }
            await TaskScheduler.Default;
            token.ThrowIfCancellationRequested();
            // ProjectReference edges can exist independently of the active build configuration.
            var unresolved = unavailable == null ? null : new HashSet<string>(roots, StringComparer.OrdinalIgnoreCase);
            if (solution != null)
            {
                var graph = solution.GetProjectDependencyGraph();
                foreach (var project in solution.Projects)
                {
                    token.ThrowIfCancellationRequested();
                    if (project.FilePath == null || !roots.Contains(project.FilePath)) continue;
                    unresolved?.Remove(project.FilePath);
                    var edges = incoming ? graph.GetProjectsThatDirectlyDependOnThisProject(project.Id)
                        : graph.GetProjectsThatThisProjectDirectlyDependsOn(project.Id);
                    foreach (var id in edges)
                    {
                        var path = FileCommandSelection.Absolute(solution.GetProject(id)?.FilePath);
                        if (path != null && seen.Add(path)) paths.Add(path);
                    }
                }
            }
            if (unresolved?.Count == roots.Count && paths.Count == 0)
                throw new NotSupportedException(Pomp.Hosting.PompLanguage.Pick("프로젝트 의존성을 확인할 수 없어요.",
                    "Project dependencies are unavailable."), unavailable);
            var incomplete = unavailable != null;
            var results = new List<ScopeItem>();
            foreach (var path in paths)
            {
                token.ThrowIfCancellationRequested();
                if (FileCommandSelection.Create(path, "project") is { } target) results.Add(ScopeItem.From(target));
                else incomplete = true;
            }
            Disambiguate(results, token);
            if (incomplete && notice != null)
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(token);
                notice(PartialResults);
            }
            token.ThrowIfCancellationRequested();
            return results;
        }
    }
}
