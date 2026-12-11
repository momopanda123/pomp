using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EnvDTE80;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Shell.TableControl;
using Microsoft.VisualStudio.Shell.TableManager;
using Microsoft.VisualStudio.Threading;
using Pomp.Diagnostics;
using Pomp.Adapters;
using Pomp.Tools;
using Microsoft.CodeAnalysis;
using Microsoft.VisualStudio.LanguageServices;
using Task = System.Threading.Tasks.Task;

namespace Pomp.VisualStudio.Adapters
{
    /// <summary>Totals of the Error List plus its first items (errors first): what a finished build reports.</summary>
    internal sealed class ErrorListSummary
    {
        public ErrorListSummary(int errorCount, int warningCount, List<ErrorListItem> items)
        {
            ErrorCount = errorCount;
            WarningCount = warningCount;
            Items = items;
        }

        /// <summary>Every error in the list, however many items <see cref="Items"/> holds.</summary>
        public int ErrorCount { get; }

        /// <summary>Every warning in the list, however many items <see cref="Items"/> holds.</summary>
        public int WarningCount { get; }

        /// <summary>At most the requested number of items; errors before warnings.</summary>
        public List<ErrorListItem> Items { get; }
    }

    /// <summary>
    /// Error List contents. Reads the Error List's table (which carries the error code that DTE does not expose) and falls
    /// back to DTE2 <c>ErrorItems</c> when the table is unavailable. The table is what the grid shows, i.e. it follows the
    /// user's Error List scope, severity toggles and search filter.
    /// </summary>
    internal sealed class ErrorListAdapter : IObservableErrorListAdapter, IDisposable
    {
        // EnvDTE.Constants.vsWindowKindErrorList
        private static readonly Guid ErrorListWindowGuid = new Guid("D78612C7-9962-4B83-95D9-268046DAD23A");

        /// <summary>
        /// How long one turn of copying Error List rows keeps the UI thread. A build can leave tens of thousands of rows, and copying
        /// them in one go would freeze Visual Studio for as long as it takes.
        /// </summary>
        private static readonly TimeSpan UiTurn = TimeSpan.FromMilliseconds(20);

        /// <summary>How long the UI thread is left alone between two such turns.</summary>
        private static readonly TimeSpan UiPause = TimeSpan.FromMilliseconds(10);

        private readonly VsAdapterContext context;
        private IWpfTableControl? observedTable;
        // The Error List's table exists only once its window has been shown; until then this checks for it so a later open refreshes.
        private System.Windows.Threading.DispatcherTimer? tableProbe;
        private Workspace? workspace;
        private EnvDTE.DocumentEvents? documents;
        private EnvDTE.BuildEvents? builds;
        private bool disposed;
        public event EventHandler? Changed;

        public ErrorListAdapter(VsAdapterContext context)
        {
            this.context = context;
        }

        public async Task InitializeAsync(CancellationToken token)
        {
            await context.Jtf.SwitchToMainThreadAsync(token);
            try
            {
                documents = context.Dte.Events.DocumentEvents; documents.DocumentSaved += OnSaved;
                builds = context.Dte.Events.BuildEvents; builds.OnBuildDone += OnBuilt;
                // No TextEditorEvents.LineChanged: while it has a subscriber, Visual Studio builds DTE text points for every change of
                // every text buffer, the Output window's included, so a build that prints thousands of lines freezes the UI thread.
                // An edit that changes the diagnostics is reported by the table (EntriesChanged).
                workspace = context.ComponentModel.GetService<VisualStudioWorkspace>();
                if (workspace != null) workspace.WorkspaceChanged += OnWorkspaceChanged;
                EnsureErrorListCreated(); ObserveTable();
            }
            catch (Exception ex) { context.LogUnexpected("Subscribe diagnostic events", ex); }
        }
        private void OnSaved(EnvDTE.Document document) => Raise();
        private void OnBuilt(EnvDTE.vsBuildScope scope, EnvDTE.vsBuildAction action) => Raise();
        private void OnWorkspaceChanged(object? sender, WorkspaceChangeEventArgs args) => Raise();
        private void OnEntriesChanged(object? sender, EventArgs args) => Raise();
        private void Raise() { if (!disposed) Changed?.Invoke(this, EventArgs.Empty); }
        private void ObserveTable()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var table = (Package.GetGlobalService(typeof(SVsErrorList)) as IErrorList)?.TableControl;
            if (ReferenceEquals(table, observedTable)) return;
            if (observedTable != null) observedTable.EntriesChanged -= OnEntriesChanged;
            observedTable = table;
            if (observedTable != null) observedTable.EntriesChanged += OnEntriesChanged;
            if (observedTable == null && tableProbe == null && !disposed)
            {
                tableProbe = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(3) };
                tableProbe.Tick += OnTableProbe; tableProbe.Start();
            }
            else if (observedTable != null && tableProbe != null) { tableProbe.Stop(); tableProbe.Tick -= OnTableProbe; tableProbe = null; }
        }
        private void OnTableProbe(object? sender, EventArgs args)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (disposed) return;
            ObserveTable();
            if (observedTable != null) Raise();
        }
        public void Dispose()
        {
            disposed = true;
            if (workspace != null) workspace.WorkspaceChanged -= OnWorkspaceChanged;
            _ = context.Jtf.RunAsync(async () =>
            {
                await context.Jtf.SwitchToMainThreadAsync();
                try
                {
                    if (observedTable != null) observedTable.EntriesChanged -= OnEntriesChanged;
                    if (tableProbe != null) { tableProbe.Stop(); tableProbe.Tick -= OnTableProbe; tableProbe = null; }
                    if (documents != null) documents.DocumentSaved -= OnSaved;
                    if (builds != null) builds.OnBuildDone -= OnBuilt;
                }
                catch (Exception) { /* IDE shutdown */ }
            });
        }
        private static IReadOnlyList<ErrorListItem> Ordered(List<ErrorListItem> items, int limit, WorkspaceFiles? files)
        {
            string PathOf(ErrorListItem item)
            {
                if (string.IsNullOrWhiteSpace(item.File)) return "";
                return (files?.Resolve(item.File!) ?? item.File!).Replace(System.IO.Path.DirectorySeparatorChar, '/');
            }
            string Bound(string? value, int maximum) => value == null ? "" : value.Length <= maximum ? value : value.Substring(0, maximum);
            // Deduplicate before the cap, using the same content fields as the problem identity.
            return items.Select(item => new { Item = item, Path = PathOf(item), Code = Bound(item.Code, 100), Message = Bound(item.Description, 3000), Line = Math.Max(0, Math.Min(10000000, item.Line ?? 0)) })
                .OrderBy(row => row.Item.Severity).ThenBy(row => row.Path, StringComparer.OrdinalIgnoreCase).ThenBy(row => row.Line)
                .ThenBy(row => row.Code, StringComparer.Ordinal).ThenBy(row => row.Message, StringComparer.Ordinal)
                .ThenBy(row => row.Item.Column ?? 0).ThenBy(row => row.Item.Project, StringComparer.Ordinal)
                .GroupBy(row => new { row.Path, row.Code, row.Message, row.Line }).Select(group => group.First().Item).Take(limit).ToArray();
        }

        /// <summary>
        /// Which files of error rows are inside the workspace. A build leaves thousands of rows for a handful of files, and resolving a
        /// path asks the file system about every directory on it: each distinct file is resolved once.
        /// </summary>
        private sealed class WorkspaceFiles
        {
            private readonly PathGuard guard;
            private readonly Dictionary<string, string?> resolved = new Dictionary<string, string?>(StringComparer.Ordinal);

            public WorkspaceFiles(string root) { guard = new PathGuard(root); }

            /// <summary>The file's full path, or null when it is outside the workspace or cannot be checked.</summary>
            public string? Resolve(string file)
            {
                if (!resolved.TryGetValue(file, out var full))
                    resolved[file] = full = guard.TryResolve(file, out var path, out _) ? path : null;
                return full;
            }
        }

        public async Task<IReadOnlyList<ErrorListItem>> ReadAsync(ErrorListFilter filter, CancellationToken cancellationToken)
        {
            filter ??= new ErrorListFilter();
            var maxItems = filter.MaxItems > 0 ? filter.MaxItems : int.MaxValue;
            var scoped = !string.IsNullOrWhiteSpace(filter.WorkspaceRoot);
            // Every row is needed before the workspace's rows can be told apart or put in order.
            var rows = await ReadRowsAsync(filter, scoped || filter.OrderByLocation ? int.MaxValue : maxItems, cancellationToken);

            // The rest needs no Visual Studio (workspace membership is file system lookups), and what the caller does with the rows
            // must not run on the UI thread either: a continuation runs on the thread that completes this read.
            await TaskScheduler.Default;
            if (!scoped && !filter.OrderByLocation) return rows;

            var files = scoped ? new WorkspaceFiles(filter.WorkspaceRoot!) : null;
            if (files != null) rows.RemoveAll(row => !string.IsNullOrWhiteSpace(row.File) && files.Resolve(row.File!) == null);
            if (filter.OrderByLocation) return Ordered(rows, maxItems, files);
            return rows.Count > maxItems ? rows.GetRange(0, maxItems) : rows;
        }

        /// <summary>
        /// Counts every error and warning in the Error List (no cap) and returns the first <paramref name="maxItems"/> items, errors
        /// first. Used by the build adapter so the reported totals do not depend on how many items are handed back. Runs (and returns)
        /// on the UI thread.
        /// </summary>
        internal async Task<ErrorListSummary> ReadSummaryAsync(int maxItems, CancellationToken cancellationToken)
        {
            var rows = await ReadRowsAsync(new ErrorListFilter(), int.MaxValue, cancellationToken);
            var errors = rows.Where(row => row.Severity == ErrorSeverity.Error).ToList();
            var warnings = rows.Where(row => row.Severity == ErrorSeverity.Warning).ToList();
            return new ErrorListSummary(errors.Count, warnings.Count, TakeErrorsFirst(errors, warnings, maxItems));
        }

        /// <summary>
        /// Copies the Error List's rows that pass the filter's severities and project and carry a diagnostic, at most
        /// <paramref name="limit"/>: the table's (what the grid shows), else DTE's. Only this needs the UI thread, so it runs there in
        /// short turns with the message loop in between, and returns there.
        /// </summary>
        private async Task<List<ErrorListItem>> ReadRowsAsync(ErrorListFilter filter, int limit, CancellationToken cancellationToken)
        {
            await context.Jtf.SwitchToMainThreadAsync(cancellationToken);

            EnsureErrorListCreated(); ObserveTable();

            var wanted = filter.Severities == null || filter.Severities.Count == 0 ? null : new HashSet<ErrorSeverity>(filter.Severities);
            try
            {
                var table = (Package.GetGlobalService(typeof(SVsErrorList)) as IErrorList)?.TableControl;
                if (table != null)
                {
                    var rows = new List<ErrorListItem>();
                    var turn = System.Diagnostics.Stopwatch.StartNew();
                    // The handles are copied first: the table may change while the message loop runs between two turns.
                    foreach (var entry in table.Entries.ToList())
                    {
                        if (rows.Count >= limit) break;
                        if (turn.Elapsed >= UiTurn)
                        {
                            await PauseAsync(cancellationToken);
                            turn.Restart();
                        }

                        var severity = ToSeverity(GetValue<object>(entry, StandardTableKeyNames.ErrorSeverity));
                        if (wanted != null && !wanted.Contains(severity)) continue;

                        var project = GetValue<string>(entry, StandardTableKeyNames.ProjectName);
                        if (!string.IsNullOrEmpty(filter.Project) && !string.Equals(project, filter.Project, StringComparison.OrdinalIgnoreCase)) continue;

                        var row = CreateItem(entry, severity, project);
                        if (HasDiagnostic(row)) rows.Add(row);
                    }

                    return rows;
                }
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                context.LogUnexpected("Reading the Error List table (falling back to DTE)", ex);
            }

            return await ReadDteRowsAsync(wanted, filter.Project, limit, cancellationToken);
        }

        /// <summary>Creates (without showing) the Error List tool window; its table only fills once the window exists.</summary>
        private void EnsureErrorListCreated()
        {
            ThreadHelper.ThrowIfNotOnUIThread();

            try
            {
                var guid = ErrorListWindowGuid;
                context.UiShell.FindToolWindow((uint)__VSFINDTOOLWIN.FTW_fForceCreate, ref guid, out _);
            }
            catch (Exception ex)
            {
                context.LogUnexpected("Creating the Error List window", ex);
            }
        }

        private static bool HasDiagnostic(ErrorListItem row) => !string.IsNullOrWhiteSpace(row.Description) || !string.IsNullOrWhiteSpace(row.Code);

        private static ErrorListItem CreateItem(ITableEntryHandle entry, ErrorSeverity severity, string? project)
        {
            var line = GetValue<object>(entry, StandardTableKeyNames.Line);
            var column = GetValue<object>(entry, StandardTableKeyNames.Column);

            return new ErrorListItem
            {
                Severity = severity,
                Code = NullIfEmpty(GetValue<string>(entry, StandardTableKeyNames.ErrorCode)),
                Description = GetValue<string>(entry, StandardTableKeyNames.Text) ?? string.Empty,
                File = NullIfEmpty(GetValue<string>(entry, StandardTableKeyNames.DocumentName)),
                Line = ToOneBased(line),
                Column = ToOneBased(column),
                Project = NullIfEmpty(project),
            };
        }

        private static List<ErrorListItem> TakeErrorsFirst(List<ErrorListItem> errors, List<ErrorListItem> warnings, int maxItems)
        {
            var items = new List<ErrorListItem>(Math.Min(maxItems, errors.Count + warnings.Count));
            items.AddRange(errors.Take(maxItems));
            if (items.Count < maxItems)
            {
                items.AddRange(warnings.Take(maxItems - items.Count));
            }

            return items;
        }

        /// <summary>The same rows from DTE (which has no error code): one COM call per property, in the same turns on the UI thread.</summary>
        private async Task<List<ErrorListItem>> ReadDteRowsAsync(HashSet<ErrorSeverity>? wanted, string? project, int limit, CancellationToken cancellationToken)
        {
            await context.Jtf.SwitchToMainThreadAsync(cancellationToken);

            var rows = new List<ErrorListItem>();
            var errorItems = ((DTE2)context.Dte).ToolWindows.ErrorList.ErrorItems;
            var count = errorItems.Count;
            var turn = System.Diagnostics.Stopwatch.StartNew();
            for (var index = 1; index <= count && rows.Count < limit; index++)
            {
                if (turn.Elapsed >= UiTurn)
                {
                    await PauseAsync(cancellationToken);
                    turn.Restart();

                    // The list may have shrunk while the message loop ran; entries that were added meanwhile are not chased.
                    count = Math.Min(count, errorItems.Count);
                    if (index > count) break;
                }

                try
                {
                    var item = errorItems.Item(index);
                    var severity = ToSeverity(item.ErrorLevel);
                    if (wanted != null && !wanted.Contains(severity)) continue;

                    var itemProject = item.Project;
                    if (!string.IsNullOrEmpty(project) && !string.Equals(itemProject, project, StringComparison.OrdinalIgnoreCase)) continue;

                    var row = CreateDteItem(item, severity, itemProject);
                    if (HasDiagnostic(row)) rows.Add(row);
                }
                catch (System.Runtime.InteropServices.COMException)
                {
                    // An item that vanished while enumerating is skipped.
                }
            }

            return rows;
        }

        /// <summary>
        /// Gives the UI thread's message loop a real turn, then continues on the UI thread. Re-posting the continuation to the UI thread
        /// right away (<c>SwitchToMainThreadAsync(alwaysYield: true)</c>) would be handled ahead of pending input again and again, so
        /// the thread pool takes a short turn first. Throws when <paramref name="cancellationToken"/> is cancelled.
        /// </summary>
        private async Task PauseAsync(CancellationToken cancellationToken)
        {
            await TaskScheduler.Default;
            await Task.Delay(UiPause, cancellationToken);
            await context.Jtf.SwitchToMainThreadAsync(cancellationToken);
        }

        private static ErrorListItem CreateDteItem(ErrorItem item, ErrorSeverity severity, string? project)
        {
            ThreadHelper.ThrowIfNotOnUIThread();

            var line = item.Line;
            var column = item.Column;
            return new ErrorListItem
            {
                Severity = severity,
                Description = item.Description ?? string.Empty,
                File = NullIfEmpty(item.FileName),
                Line = line > 0 ? line : (int?)null,
                Column = column > 0 ? column : (int?)null,
                Project = NullIfEmpty(project),
            };
        }

        private static T? GetValue<T>(ITableEntryHandle entry, string key)
            where T : class
        {
            return entry.TryGetValue(key, out var value) ? value as T : null;
        }

        private static ErrorSeverity ToSeverity(object? category)
        {
            if (category == null)
            {
                return ErrorSeverity.Message;
            }

            switch (Convert.ToInt32(category))
            {
                case (int)__VSERRORCATEGORY.EC_ERROR:
                    return ErrorSeverity.Error;
                case (int)__VSERRORCATEGORY.EC_WARNING:
                    return ErrorSeverity.Warning;
                default:
                    return ErrorSeverity.Message;
            }
        }

        private static ErrorSeverity ToSeverity(vsBuildErrorLevel level)
        {
            switch (level)
            {
                case vsBuildErrorLevel.vsBuildErrorLevelHigh:
                    return ErrorSeverity.Error;
                case vsBuildErrorLevel.vsBuildErrorLevelMedium:
                    return ErrorSeverity.Warning;
                default:
                    return ErrorSeverity.Message;
            }
        }

        /// <summary>Table lines/columns are 0-based (the grid shows +1); anything negative or missing means "no location".</summary>
        private static int? ToOneBased(object? zeroBased)
        {
            if (zeroBased == null)
            {
                return null;
            }

            var value = Convert.ToInt32(zeroBased);
            return value >= 0 ? value + 1 : (int?)null;
        }

        private static string? NullIfEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;
    }
}
