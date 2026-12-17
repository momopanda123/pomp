using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Pomp.Adapters;
using Pomp.Diagnostics;
using Pomp.Hosting;
using Pomp.Tools;

// Desktop boundary for a real PompSession without VS. The knowledge-only checks also supply native session notifications.
internal sealed class OfflineKnowledgeHost : IPompHostEnvironment, IVsAdapterFactory, ISolutionAdapter, IEditorAdapter, IErrorListAdapter, ITextBufferAdapter
{
    private readonly string root;
    private const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance;

    internal OfflineKnowledgeHost(string workspace, string data)
    {
        root = workspace;
        DataDirectory = Directory.CreateDirectory(data).FullName;
        File.WriteAllText(Path.Combine(root, "source.cs"), "\n\n\n\nprivate line 8\n\nselected();");
    }

    internal PompSession Session(PompSessionOptions options) => new PompSession(new KnowledgeGuardChecks.Approver(), this, this,
        new CustomToolRegistry(), NullPompLogger.Instance, null, options);

    internal void Command(PompSession session, string action, string? plan = null, string? requested = null, JObject? fields = null)
    {
        var payload = new JObject { ["requestId"] = Guid.NewGuid().ToString("N"), ["root"] = requested ?? root, ["action"] = action };
        if (plan != null) payload["planId"] = plan;
        if (fields != null) payload.Merge(fields);
        var command = typeof(PompSession).GetMethod("HandleKnowledgeAsync", Private)!;
        ((Task)command.Invoke(session, new object[] { payload })!).GetAwaiter().GetResult();
    }

    internal static void PrepareTurn(PompSession session, string promptId, string? selectionText)
    {
        var prepare = typeof(PompSession).GetMethod("PrepareTurnKnowledgeAsync", Private)!;
        ((Task)prepare.Invoke(session, new object?[] { promptId, selectionText, null, null, CancellationToken.None })!).GetAwaiter().GetResult();
    }

    internal static void SelectedForTurn(PompSession session, string id)
    {
        typeof(PompSession).GetField("_knowledgeTurnAuto", Private)!.SetValue(session, new[] { id });
        session.RefreshSharedKnowledge();
    }

    internal static void FinishTurn(PompSession session, string promptId) =>
        typeof(PompSession).GetMethod("ChangeKnowledgeTurn", Private)!.Invoke(session, new object?[] { null, promptId });

    internal string Open(PompSession session, string id)
    {
        Command(session, "refresh"); // Must work even before an engine has supplied a working directory.
        if (session.KnowledgeRoot != root) throw new InvalidOperationException("No offline knowledge workspace.");
        var directory = Path.Combine(DataDirectory, "engine-" + id);
        typeof(PompSession).GetField("_workingDirectory", Private)!.SetValue(session, root);
        typeof(PompSession).GetMethod("PrepareRoleMemory", Private)!.Invoke(session, new object[] { directory });
        typeof(PompSession).GetMethod("KnowledgeSessionObserved", Private)!.Invoke(session, new object[] { id });
        return directory;
    }

    public string HostVersion => "test";
    public string VsVersion => "test";
    public string ExtensionDirectory => Path.Combine(DataDirectory, "extensions");
    public string DataDirectory { get; }
    public Task<string> GetWorkspaceRootAsync(CancellationToken token) => Task.FromResult(root);
    public void ShowLog() => throw new NotSupportedException();
    public void ShowSettings() => throw new NotSupportedException();
    public IEditorAdapter Editor => this;
    public ISolutionAdapter Solution => this;
    public IErrorListAdapter ErrorList => this;
    public ITextBufferAdapter TextBuffers => this;
    public Task<BufferSnapshot?> ReadAsync(string path, CancellationToken token) => Task.FromResult<BufferSnapshot?>(null);
    public Task<BufferEditResult> ApplyEditsAsync(BufferEditRequest request, CancellationToken token) => throw new NotSupportedException();
    public Task HoldDiskEditAsync(Guid id, IReadOnlyList<string> paths, CancellationToken token) => throw new NotSupportedException();
    public Task ShowDiskEditAsync(Guid id, string path, byte[]? before, byte[]? after, CancellationToken token) => throw new NotSupportedException();
    public IDebuggerAdapter Debugger => throw new NotSupportedException();
    public IBookmarkAdapter Bookmarks => throw new NotSupportedException();
    public IBuildAdapter Build => throw new NotSupportedException();
    public IOutputWindowAdapter Output => throw new NotSupportedException();
    public IGitAdapter Git => throw new NotSupportedException();
    public ITestAdapter Tests => throw new NotSupportedException();
    public event EventHandler? SolutionChanged;
    public void Close() => SolutionChanged?.Invoke(this, EventArgs.Empty);
    public Task<SolutionInfo?> GetSolutionInfoAsync(CancellationToken token) => throw new NotSupportedException();
    public Task<SolutionInfo?> GetSolutionLocationAsync(CancellationToken token) => Task.FromResult<SolutionInfo?>(null);
    public Task<IReadOnlyList<SolutionNode>> QueryAsync(SolutionQuery query, CancellationToken token) => throw new NotSupportedException();
    public Task<ProjectItemResult> AddFileAsync(string projectName, string path, string? content, CancellationToken token) => throw new NotSupportedException();
    public Task<ProjectItemResult> RemoveFileAsync(string path, CancellationToken token) => throw new NotSupportedException();
    public Task<ProjectItemResult> RenameFileAsync(string path, string name, CancellationToken token) => throw new NotSupportedException();
    public Task<IReadOnlyDictionary<string, string?>> GetMsBuildPropertiesAsync(string project, IReadOnlyList<string> names, CancellationToken token) => throw new NotSupportedException();
    public Task<IReadOnlyList<PackageInfo>> ListPackagesAsync(string? project, CancellationToken token) => throw new NotSupportedException();
    public Task<ActiveDocumentInfo?> GetActiveDocumentAsync(CancellationToken token) => Task.FromResult<ActiveDocumentInfo?>(null);
    public Task<IReadOnlyList<OpenDocumentInfo>> GetOpenDocumentsAsync(CancellationToken token) => Task.FromResult<IReadOnlyList<OpenDocumentInfo>>(Array.Empty<OpenDocumentInfo>());
    public Task<bool> OpenDocumentAsync(string path, int? line, CancellationToken token) => throw new NotSupportedException();
    public Task<CommandExecutionResult> ExecuteCommandAsync(string name, string? args, CancellationToken token) => throw new NotSupportedException();
    public Task<IReadOnlyList<ErrorListItem>> ReadAsync(ErrorListFilter filter, CancellationToken token) => Task.FromResult<IReadOnlyList<ErrorListItem>>(Array.Empty<ErrorListItem>());
}
