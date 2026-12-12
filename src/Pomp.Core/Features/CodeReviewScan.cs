using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Pomp.Adapters;
using Pomp.Hosting;
using Pomp.Tools;

namespace Pomp.Features
{
    /// <summary>One read-only scan. Roslyn supplies syntax findings; VS supplies native source snapshots and existing diagnostics.</summary>
    public sealed class CodeReviewScan
    {
        private static readonly HashSet<string> CppExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".c", ".cc", ".cpp", ".cxx", ".c++", ".h", ".hh", ".hpp", ".hxx", ".h++", ".inl", ".ipp", ".tpp", ".ixx", ".cppm", ".cxxm",
        };
        private readonly ITextBufferAdapter buffers;
        private readonly HashSet<string> attempted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private int files, characters, hashCharacters, diagnostics, omitted;
        private bool sourceLimit;

        public CodeReviewScan(string root, string? path, ITextBufferAdapter buffers)
        {
            Guard = new PathGuard(root);
            Target = path == null ? null : Guard.Resolve(path);
            this.buffers = buffers;
        }

        private PathGuard Guard { get; }
        public string? Target { get; }
        public bool IsCppTarget => Target != null && IsCpp(Target);
        public List<ReviewFinding> Findings { get; } = new List<ReviewFinding>();
        public List<string> Notices { get; } = new List<string>();
        public bool Limited { get; set; }

        public bool TryResolveSyntaxPath(string? path, out string file) =>
            Guard.TryResolve(path, out file, out _) && !IsCpp(file) &&
            (Target == null || string.Equals(file, Target, StringComparison.OrdinalIgnoreCase));

        public async Task<CodeReviewResult> FinishAsync(ISolutionAdapter projects, IEditorAdapter editor, IErrorListAdapter errors, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            // Read diagnostic locations first so even a file near the end of a large project can have current evidence.
            await ReadDiagnosticsAsync(errors, token).ConfigureAwait(false);
            if (Target == null && !sourceLimit)
            {
                IReadOnlyList<OpenDocumentInfo> open = Array.Empty<OpenDocumentInfo>();
                IReadOnlyList<SolutionNode> nodes = Array.Empty<SolutionNode>();
                try { open = await editor.GetOpenDocumentsAsync(token).ConfigureAwait(false); }
                catch (COMException)
                {
                    Limited = true;
                    Notices.Add(PompLanguage.Pick("VS에서 열린 문서 목록을 읽지 못했어요.", "VS open documents could not be listed."));
                }
                try { nodes = await projects.QueryAsync(new SolutionQuery { Depth = 20, MaxResults = 20000 }, token).ConfigureAwait(false); }
                catch (Exception ex) when (ex is COMException || ex is IOException || ex is UnauthorizedAccessException)
                {
                    Limited = true;
                    Notices.Add(PompLanguage.Pick("VS 프로젝트 파일 목록을 읽지 못해 소스 범위가 제한됐어요.", "VS project file enumeration failed; source coverage is partial."));
                }
                // The hierarchy query may complete on the VS UI thread; path checks touch the filesystem.
                await Task.Run(() => ReadFilesAsync(open.Select(d => d.Path).Concat(WorkspaceFileSearch.Flatten(nodes)), token), token).ConfigureAwait(false);
            }
            else if (Target != null && IsCppTarget && !attempted.Contains(Target))
                await CaptureAsync(Target, token).ConfigureAwait(false);

            if (attempted.Count > 0)
            {
                Notices.Add(PompLanguage.Pick(
                    $"C/C++ 소스·헤더 {files}개 읽음 · 기존 VS 오류 목록 진단 {diagnostics}개. C/C++ 구문 검사나 컴파일은 하지 않았어요. read_buffer로 현재 코드를 확인하세요.",
                    $"C/C++ sources and headers read: {files} · existing VS Error List diagnostics: {diagnostics}. No C/C++ syntax check or compilation. Inspect current code with read_buffer."));
                if (omitted > 0) Notices.Add(PompLanguage.Pick($"읽을 수 없거나 너무 큰 C/C++ 파일 {omitted}개 제외", $"Unreadable, binary or oversized C/C++ files omitted: {omitted}"));
                if (sourceLimit) Notices.Add(PompLanguage.Pick("C/C++ 소스 읽기 한도에 도달했어요.", "C/C++ source read limit reached."));
                if (files > hashes.Count) Notices.Add(PompLanguage.Pick($"cppSources에는 해시 {hashes.Count}개만 표시해요.", $"cppSources lists only {hashes.Count} source hashes."));
            }
            return new CodeReviewResult(Findings, Notices) { CppSourceHashes = hashes, Limited = Limited || omitted > 0 || sourceLimit || files > hashes.Count };
        }

        private async Task ReadDiagnosticsAsync(IErrorListAdapter errors, CancellationToken token)
        {
            // Scope and sort once. Applying a row cap before filtering to the requested file can hide all of its diagnostics.
            var rows = await errors.ReadAsync(new ErrorListFilter { WorkspaceRoot = Guard.Root, OrderByLocation = true, MaxItems = 0 }, token).ConfigureAwait(false);
            var snapshots = new Dictionary<string, BufferSnapshot?>(StringComparer.OrdinalIgnoreCase);
            // Ordered rows often repeat the same file thousands of times. Resolve its directory chain just once per run.
            string? previous = null;
            string file = "";
            foreach (var row in rows)
            {
                token.ThrowIfCancellationRequested();
                if (previous != row.File)
                {
                    if (string.IsNullOrWhiteSpace(row.File)) file = "";
                    else if (!Guard.TryResolve(row.File, out file, out _)) { previous = ""; continue; }
                    previous = row.File;
                }
                if (Target != null && !string.Equals(file, Target, StringComparison.OrdinalIgnoreCase)) continue;
                if (Findings.Any(f => f.Origin == "syntax" && f.Line == row.Line && f.Code == row.Code && string.Equals(f.Path, file, StringComparison.OrdinalIgnoreCase))) continue;
                if (Findings.Count >= 200)
                {
                    Limited = true;
                    Notices.Add(PompLanguage.Pick("추가 VS 진단 제외", "Additional VS diagnostics omitted."));
                    break;
                }
                var line = Math.Max(0, Math.Min(10000000, row.Line ?? 0));
                var severity = row.Severity == ErrorSeverity.Error ? "error" : row.Severity == ErrorSeverity.Warning ? "warning" : "suggestion";
                string hash = "", evidence = "";
                if (IsCpp(file))
                {
                    diagnostics++;
                    if (!snapshots.TryGetValue(file, out var snapshot))
                        snapshots[file] = snapshot = await CaptureAsync(file, token).ConfigureAwait(false);
                    if (snapshot != null)
                    {
                        hash = snapshot.ContentHash;
                        // A live line is context, not proof that an older diagnostic still applies.
                        if (line > 0) evidence = Bound(TextLines.Extract(snapshot.Text, line, line).FirstOrDefault().Value ?? "", 500);
                    }
                }
                Findings.Add(new ReviewFinding("ide", severity, Bound(row.Code ?? "", 100), Bound(row.Description, 1000), file, line, hash, evidence));
            }
        }

        private async Task ReadFilesAsync(IEnumerable<string?> paths, CancellationToken token)
        {
            foreach (var path in paths)
            {
                token.ThrowIfCancellationRequested();
                if (sourceLimit) break;
                if (path == null || !IsCpp(path) || !Guard.TryResolve(path, out var file, out _) || attempted.Contains(file)) continue;
                await CaptureAsync(file, token).ConfigureAwait(false);
            }
        }

        private async Task<BufferSnapshot?> CaptureAsync(string file, CancellationToken token)
        {
            if (attempted.Count >= 2000 || characters >= 8000000) { sourceLimit = true; return null; }
            attempted.Add(file);
            BufferSnapshot? snapshot;
            try { snapshot = await buffers.ReadAsync(file, token).ConfigureAwait(false); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is COMException) { omitted++; return null; }
            if (snapshot == null) { omitted++; return null; }
            characters += snapshot.Text.Length;
            if (characters > 8000000) { sourceLimit = true; return null; }
            if (snapshot.Text.Length > 500000 || snapshot.Text.IndexOf('\0') >= 0) { omitted++; return null; }
            files++;
            var display = Guard.ToDisplayPath(file);
            if (hashCharacters + display.Length + snapshot.ContentHash.Length <= 12000)
            {
                hashes.Add(display, snapshot.ContentHash);
                hashCharacters += display.Length + snapshot.ContentHash.Length;
            }
            return snapshot;
        }

        private static bool IsCpp(string path)
        {
            // Open document monikers need not be valid local paths.
            var dot = path.LastIndexOf('.');
            return dot >= 0 && CppExtensions.Contains(path.Substring(dot));
        }
        private static string Bound(string text, int limit) => text.Length <= limit ? text : text.Substring(0, limit);
    }
}
