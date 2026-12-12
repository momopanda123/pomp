using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using Microsoft.VisualStudio.LanguageServices;
using Microsoft.VisualStudio.Threading;
using Pomp.Adapters;
using Pomp.Features;
using Pomp.Hosting;
using Pomp.Tools;
using Task = System.Threading.Tasks.Task;
namespace Pomp.VisualStudio.Adapters
{
    /// <summary>Fresh syntax diagnostics plus existing IDE diagnostics. No build, generator or analyzer execution is requested.</summary>
    internal sealed class RoslynCodeReviewSource : ICodeReviewSource
    {
        private readonly VsAdapterContext context;
        private readonly IErrorListAdapter errors;
        private readonly ITextBufferAdapter buffers;
        private readonly IEditorAdapter editor;
        private readonly ISolutionAdapter projects;
        public RoslynCodeReviewSource(VsAdapterContext context, IErrorListAdapter errors, ITextBufferAdapter buffers, IEditorAdapter editor, ISolutionAdapter projects)
        { this.context = context; this.errors = errors; this.buffers = buffers; this.editor = editor; this.projects = projects; }
        public async Task<CodeReviewResult> ReviewAsync(string root, string? path, CancellationToken token)
        {
            await TaskScheduler.Default;
            var scan = new CodeReviewScan(root, path, buffers);
            if (!scan.IsCppTarget)
            {
                await context.Jtf.SwitchToMainThreadAsync(token);
                var solution = context.ComponentModel.GetService<VisualStudioWorkspace>()?.CurrentSolution;
                await TaskScheduler.Default;
                if (solution == null)
                    scan.Notices.Add(PompLanguage.Pick("Roslyn 작업 영역이 없어 구문 검사를 건너뛰었어요.", "Roslyn workspace unavailable; syntax checks skipped."));
                else
                    await ReadSyntaxAsync(solution, scan, token).ConfigureAwait(false);
            }
            return await scan.FinishAsync(projects, editor, errors, token).ConfigureAwait(false);
        }

        private static async Task ReadSyntaxAsync(Solution solution, CodeReviewScan scan, CancellationToken token)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int files = 0, characters = 0, oversized = 0;
            foreach (var document in solution.Projects.SelectMany(p => p.Documents))
            {
                token.ThrowIfCancellationRequested();
                if (!document.SupportsSyntaxTree || !scan.TryResolveSyntaxPath(document.FilePath, out var file) || !seen.Add(file)) continue;
                if (files >= 2000 || characters >= 8000000 || scan.Findings.Count >= 150) { scan.Limited = true; break; }
                var text = await document.GetTextAsync(token).ConfigureAwait(false);
                if (text.Length > 500000) { oversized++; continue; }
                if (characters + text.Length > 8000000) { scan.Limited = true; break; }
                var tree = await document.GetSyntaxTreeAsync(token).ConfigureAwait(false);
                if (tree == null) continue;
                files++; characters += text.Length;
                string? hash = null;
                foreach (var diagnostic in tree.GetDiagnostics(token))
                {
                    if (diagnostic.Severity == DiagnosticSeverity.Hidden) continue;
                    if (scan.Findings.Count >= 150) { scan.Limited = true; break; }
                    hash ??= ContentHash.Compute(text.ToString());
                    var location = diagnostic.Location.GetLineSpan();
                    scan.Findings.Add(new ReviewFinding("syntax", Severity(diagnostic.Severity), diagnostic.Id, Bound(diagnostic.GetMessage(), 1000), file, location.StartLinePosition.Line + 1, hash));
                }
                if (scan.Target != null) break;
            }
            scan.Notices.Add(PompLanguage.Pick("Roslyn 구문 검사 · 문서 " + files + "개", "Roslyn syntax checks · " + files + " documents"));
            if (scan.Limited) scan.Notices.Add(PompLanguage.Pick("Roslyn 검토 한도에 도달했어요.", "Roslyn review limit reached."));
            if (oversized > 0)
            {
                scan.Limited = true;
                scan.Notices.Add(PompLanguage.Pick("큰 Roslyn 문서 " + oversized + "개 제외", "Oversized Roslyn documents omitted: " + oversized));
            }
        }
        public async Task<bool> VerifyEvidenceAsync(string root, string path, string hash, int line, string evidence, CancellationToken token)
        {
            await TaskScheduler.Default;
            var file = new PathGuard(root).Resolve(path);
            var snapshot = await buffers.ReadAsync(file, token).ConfigureAwait(false);
            if (snapshot == null || snapshot.ContentHash != hash || snapshot.Text.Length > 1000000 || line <= 0 || string.IsNullOrWhiteSpace(evidence) || evidence.Length > 500) return false;
            var text = SourceText.From(snapshot.Text);
            if (line > text.Lines.Count) return false;
            var start = text.Lines[line - 1].Start; var end = text.Lines[Math.Min(text.Lines.Count - 1, line + 2)].End;
            var fragment = text.ToString(TextSpan.FromBounds(start, Math.Min(end, start + 4000)));
            var offset = fragment.IndexOf(evidence, StringComparison.Ordinal);
            return offset >= 0 && start + offset <= text.Lines[line - 1].End;
        }
        public async Task<bool> NavigateAsync(string root, string path, int line, CancellationToken token)
        {
            await TaskScheduler.Default;
            return await editor.OpenDocumentAsync(new PathGuard(root).Resolve(path), Math.Max(1, line), token).ConfigureAwait(false);
        }
        private static string Severity(DiagnosticSeverity severity) => severity == DiagnosticSeverity.Error ? "error" : severity == DiagnosticSeverity.Warning ? "warning" : "suggestion";
        private static string Bound(string text, int limit) => text.Length <= limit ? text : text.Substring(0, limit);
    }
}
