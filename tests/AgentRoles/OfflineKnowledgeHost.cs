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
internal sealed class OfflineKnowledgeHost : IPompHostEnvironment, IVsAdapterFactory, ISolutionAdapter, IEditorAdapter, IErrorListAdapter, ITextBufferAdapter, IWorkSymbolResolver, IWorkspaceSymbolSearch
{
    private readonly string root;
    private const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance;
    internal readonly List<(string Path, int? Line)> OpenedDocuments = new List<(string Path, int? Line)>();

    internal OfflineKnowledgeHost(string workspace, string data)
    {
        root = workspace;
        DataDirectory = Directory.CreateDirectory(data).FullName;
        File.WriteAllText(Path.Combine(root, "source.cs"), "\n\n\n\nprivate line 8\n\nselected();");
    }

    internal PompSession Session(PompSessionOptions options, CustomToolRegistry? tools = null, KnowledgeGuardChecks.Approver? settings = null) =>
        new PompSession(settings ?? new KnowledgeGuardChecks.Approver(), this, this,
        tools ?? new CustomToolRegistry(), NullPompLogger.Instance, null, options);

    internal void Command(PompSession session, string action, string? plan = null, string? requested = null, JObject? fields = null)
    {
        var payload = new JObject { ["requestId"] = Guid.NewGuid().ToString("N"), ["root"] = requested ?? root, ["action"] = action };
        if (plan != null) payload["planId"] = plan;
        if (fields != null) payload.Merge(fields);
        var command = typeof(PompSession).GetMethod("HandleKnowledgeAsync", Private)!;
        ((Task)command.Invoke(session, new object[] { payload })!).GetAwaiter().GetResult();
    }

    private sealed class CaptureChannel : Pomp.Ui.IUiChannel
    {
        private readonly TaskCompletionSource<JObject> reply = new TaskCompletionSource<JObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly string reqId;
        internal CaptureChannel(string reqId) => this.reqId = reqId;
        public bool IsReady => true;
        public event EventHandler<Pomp.Ui.UiMessage>? MessageReceived;
        internal void SignalReady() => MessageReceived?.Invoke(this, new Pomp.Ui.UiMessage(Pomp.Ui.UiMessageTypes.UiReady));
        internal Task<JObject> ReplyTask => reply.Task;
        public Task PostAsync(Pomp.Ui.UiMessage message, CancellationToken cancellationToken = default)
        {
            if (message.Type is Pomp.Ui.UiMessageTypes.RulesReply or Pomp.Ui.UiMessageTypes.KnowledgeState or Pomp.Ui.UiMessageTypes.AgentHooksState
                or Pomp.Ui.UiMessageTypes.WorkspaceBasketTokens or "workspace/tokenCount" &&
                message.Payload is JObject obj && (string?)obj["requestId"] == reqId)
                reply.TrySetResult(obj);
            return Task.CompletedTask;
        }
    }

    internal JObject RulesCommand(PompSession session, string action, JObject? fields = null) =>
        Request(session, "HandleRulesAsync", action, fields);

    internal JObject AgentHooksState(PompSession session, JObject? selection = null)
    {
        var fields = new JObject { ["root"] = root, ["sessionId"] = session.ConversationId ?? "" };
        if (selection != null) fields.Merge(selection);
        return Request(session, "HandleAgentHooksAsync", selection == null ? "refresh" : "clearRuns", fields);
    }

    internal JObject KnowledgeCommand(PompSession session, string action, JObject fields) =>
        Request(session, "HandleKnowledgeAsync", action, fields);

    internal JObject CountTokens(PompSession session, JObject fields, bool draft = false) =>
        Request(session, draft ? "CountDraftTokensAsync" : "HandleCountBasketTokensAsync", "count", fields);

    private JObject Request(PompSession session, string handler, string action, JObject? fields)
    {
        var reqId = Guid.NewGuid().ToString("N");
        var payload = new JObject { ["requestId"] = reqId, ["action"] = action };
        if (handler is "HandleKnowledgeAsync" or "CountDraftTokensAsync" or "HandleCountBasketTokensAsync") payload["root"] = root;
        if (fields != null) payload.Merge(fields);
        var channel = new CaptureChannel(reqId);
        session.AttachUi(channel);
        try
        {
            channel.SignalReady();
            var command = typeof(PompSession).GetMethod(handler, Private)!;
            ((Task)command.Invoke(session, new object[] { payload })!).GetAwaiter().GetResult();
            if (!channel.ReplyTask.Wait(TimeSpan.FromSeconds(30)))
                throw new InvalidOperationException("No reply from " + handler + " for " + action);
            return channel.ReplyTask.Result;
        }
        finally
        {
            session.DetachUi(channel);
        }
    }

    internal static void PrepareTurn(PompSession session, string promptId, string? selectionText)
    {
        var prepare = typeof(PompSession).GetMethod("PrepareTurnContextAsync", Private)!;
        ((Task)prepare.Invoke(session, new object?[] { promptId, selectionText, null, null, null, CancellationToken.None })!).GetAwaiter().GetResult();
    }

    internal static void SelectedForTurn(PompSession session, string id)
    {
        typeof(PompSession).GetField("_knowledgeTurnAuto", Private)!.SetValue(session, new[] { id });
        session.RefreshSharedKnowledge();
    }

    internal static void FinishTurn(PompSession session, string promptId) =>
        typeof(PompSession).GetMethod("ChangeContextTurn", Private)!.Invoke(session, new object?[] { null, promptId });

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
    internal Dictionary<string, string>? LiveBuffers;
    internal readonly List<string> BufferReads = new List<string>();
    public Task<BufferSnapshot?> ReadAsync(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (LiveBuffers == null) return Task.FromResult<BufferSnapshot?>(null);
        BufferReads.Add(path);
        var open = LiveBuffers.TryGetValue(path, out var text);
        if (!open && !File.Exists(path)) return Task.FromResult<BufferSnapshot?>(null);
        var content = open ? text! : File.ReadAllText(path);
        return Task.FromResult<BufferSnapshot?>(new BufferSnapshot
        {
            Path = path, Text = content, ContentHash = ContentHash.Compute(content), IsOpenInEditor = open, IsDirty = open,
        });
    }
    public Task<BufferEditResult> ApplyEditsAsync(BufferEditRequest request, CancellationToken token) => throw new NotSupportedException();
    public Task HoldDiskEditAsync(Guid id, IReadOnlyList<string> paths, CancellationToken token) => throw new NotSupportedException();
    public Task ShowDiskEditAsync(Guid id, string path, byte[]? before, byte[]? after, CancellationToken token) => throw new NotSupportedException();
    internal IDebuggerAdapter? DebuggerAdapter;
    public IDebuggerAdapter Debugger => DebuggerAdapter ?? throw new NotSupportedException();
    public IBookmarkAdapter Bookmarks => throw new NotSupportedException();
    public IBuildAdapter Build => throw new NotSupportedException();
    public IOutputWindowAdapter Output => throw new NotSupportedException();
    public IGitAdapter Git => throw new NotSupportedException();
    public ITestAdapter Tests => throw new NotSupportedException();
    public event EventHandler? SolutionChanged;
    public void Close() => SolutionChanged?.Invoke(this, EventArgs.Empty);
    internal SolutionNode? Hierarchy;
    public Task<SolutionInfo?> GetSolutionInfoAsync(CancellationToken token) => Hierarchy == null ? throw new NotSupportedException()
        : Task.FromResult<SolutionInfo?>(new SolutionInfo { Name = Hierarchy.Name, SolutionPath = Hierarchy.Path, RootDirectory = root });
    public Task<SolutionInfo?> GetSolutionLocationAsync(CancellationToken token) => Task.FromResult<SolutionInfo?>(null);
    public Task<IReadOnlyList<SolutionNode>> QueryAsync(SolutionQuery query, CancellationToken token) =>
        Task.FromResult<IReadOnlyList<SolutionNode>>(new[] { Hierarchy ?? throw new NotSupportedException() });
    public Task<ProjectItemResult> AddFileAsync(string projectName, string path, string? content, CancellationToken token) => throw new NotSupportedException();
    public Task<ProjectItemResult> RemoveFileAsync(string path, CancellationToken token) => throw new NotSupportedException();
    public Task<ProjectItemResult> RenameFileAsync(string path, string name, CancellationToken token) => throw new NotSupportedException();
    public Task<IReadOnlyDictionary<string, string?>> GetMsBuildPropertiesAsync(string project, IReadOnlyList<string> names, CancellationToken token) => throw new NotSupportedException();
    internal IReadOnlyList<PackageInfo>? Packages;
    public Task<IReadOnlyList<PackageInfo>> ListPackagesAsync(string? project, CancellationToken token) => Task.FromResult(Packages ?? throw new NotSupportedException());
    internal ActiveDocumentInfo? ActiveDocument;
    public Task<ActiveDocumentInfo?> GetActiveDocumentAsync(CancellationToken token) => Task.FromResult(ActiveDocument);
    internal Func<Func<Task>, Task<List<Pomp.Ui.WorkspaceFileEntry>?>>? FindDeclarations;
    public Task<List<Pomp.Ui.WorkspaceFileEntry>?> FindSymbolsAsync(string workspace, string query, int limit, Func<Task> populateIndex, CancellationToken token) =>
        workspace == root && FindDeclarations != null ? FindDeclarations(populateIndex) : Task.FromResult<List<Pomp.Ui.WorkspaceFileEntry>?>(null);
    internal Func<IReadOnlyList<Pomp.Ui.ComposerPrefillFile>, string, IReadOnlyList<Pomp.Ui.WorkRange>?>? Resolve;
    public Task<IReadOnlyList<Pomp.Ui.WorkRange>?> ResolveSymbolsAsync(string workspace, IReadOnlyList<Pomp.Ui.ComposerPrefillFile> files, string text, CancellationToken token) =>
        Task.FromResult(workspace == root ? Resolve?.Invoke(files, text) : null);
    internal IReadOnlyList<OpenDocumentInfo> OpenDocuments { get; set; } = Array.Empty<OpenDocumentInfo>();
    public Task<IReadOnlyList<OpenDocumentInfo>> GetOpenDocumentsAsync(CancellationToken token) => Task.FromResult(OpenDocuments);
    public Task<bool> OpenDocumentAsync(string path, int? line, CancellationToken token)
    {
        OpenedDocuments.Add((path, line));
        return Task.FromResult(true);
    }
    public Task<CommandExecutionResult> ExecuteCommandAsync(string name, string? args, CancellationToken token) => throw new NotSupportedException();
    public Task<IReadOnlyList<ErrorListItem>> ReadAsync(ErrorListFilter filter, CancellationToken token) => Task.FromResult<IReadOnlyList<ErrorListItem>>(Array.Empty<ErrorListItem>());
}
