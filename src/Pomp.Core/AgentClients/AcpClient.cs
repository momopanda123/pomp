using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Pomp.Bridge;
using Pomp.Diagnostics;
using Pomp.Features;
using Pomp.Hosting;
using Pomp.Internal;
using Pomp.Tools;
using Pomp.Ui;

namespace Pomp.AgentClients
{
    /// <summary>One agy acp process and one ACP v1 session. Authentication and the agent loop belong to agy.</summary>
    internal sealed partial class AcpClient : IDisposable
    {
        private const string BrowserLogin = "oauth-personal";
        private readonly IOmpProcessLauncher _launcher;
        private readonly IPompLogger _logger;
        private readonly Func<string?>? _locator;
        private readonly object _gate = new object();
        private readonly SemaphoreSlim _configure = new SemaphoreSlim(1, 1);
        private AcpConnection? _connection;
        private volatile AcpConfiguration _configuration = new AcpConfiguration(null);
        private readonly object _usageGate = new object();
        private volatile ContextUsagePayload? _usage;
        private long _contextRevision;
        private Dictionary<(string Session, string Model), long>? _modelWindows;
        internal ContextUsagePayload? ContextUsage => _usage;
        internal (ContextUsagePayload? Usage, ModelInfoPayload Model, bool Anchored) ContextState()
        {
            lock (_usageGate) return (_usage, Model, _contextRevision != 0);
        }
        internal long ContextRevision => Interlocked.Read(ref _contextRevision);
        private volatile List<JObject>? _earlyUpdates;
        private string _root = string.Empty;
        private bool _canList, _supportsResume;
        private JObject? _sessionMeta;
        internal string? AppendedInstructions => _sessionMeta.GetObject("antigravity").GetObject("systemPrompt").GetString("append");
        // An empty session/new need not appear in session/list after the CLI exits.
        internal bool CanResume { get; private set; }
        /// <summary>
        /// The CLI's whole list for this workspace does not name the session to open. A failed or unreadable list, a session listed for
        /// another workspace and a refused session/load are not that.
        /// </summary>
        internal bool SessionMissing { get; private set; }
        internal (DateTime? Created, DateTime? Updated, DateTime? LastMessage) BeforeLoadUtc { get; private set; }
        private bool _disposed;
        private Turn? _turn;

        public AcpClient(IOmpProcessLauncher launcher, IPompLogger logger, Func<string?>? locator)
        {
            _launcher = launcher;
            _logger = logger;
            _locator = locator;
        }

        public static string? FindExecutable() => AcpExecutable.Find();

        public Func<JObject, CancellationToken, Task<JToken>>? Permission { get; set; }
        public event Action<JObject>? Update;
        public string SessionId { get; private set; } = string.Empty;
        public Task Completion => Connection.Completion;
        public JArray Models => _configuration.Models;
        public ModelInfoPayload Model => _configuration.Model;
        public string? Thinking => _configuration.Thinking;
        public JArray ThinkingLevels => _configuration.ThinkingLevels;
        internal string? Mode => _configuration.Mode;

        private AcpConnection Connection => _connection ?? throw new InvalidOperationException(PompLanguage.Pick(
            "Antigravity CLI에 연결되지 않았어요.", "Antigravity CLI is not connected."));

        /// <param name="replaceMissing">Asked when the session is <see cref="SessionMissing"/>: whether to open a new one instead.</param>
        public async Task OpenAsync(string root, string? sessionId, bool allowLogin, AcpMcpServer mcp, CancellationToken token,
            bool resumeIfAvailable = false, Func<bool, bool, IReadOnlyList<JObject>>? extraMcpServers = null, Func<bool>? replaceMissing = null)
        {
            token.ThrowIfCancellationRequested();
            var mcpServer = mcp.Descriptor;
            var workspace = new PathGuard(root);
            var executable = _locator == null ? AcpExecutable.Find(workspace) : _locator();
            if (string.IsNullOrWhiteSpace(executable)) throw new FileNotFoundException(PompLanguage.Pick(
                "Antigravity CLI(agy.exe)를 찾지 못했어요. CLI를 설치하고 Visual Studio를 다시 시작하세요.",
                "Antigravity CLI (agy.exe) was not found. Install the CLI and restart Visual Studio."));

            lock (_gate)
            {
                if (_disposed) throw new ObjectDisposedException(nameof(AcpClient));
                if (_connection != null) throw new InvalidOperationException(PompLanguage.Pick(
                    "이미 Antigravity CLI에 연결되어 있어요.", "This client is already connected to Antigravity CLI."));
                _root = workspace.Root;
                var launch = new OmpLaunchOptions { ExecutablePath = executable!, WorkingDirectory = _root, Arguments = { "acp" } };
                if (mcp.EditGate is { } editGate)
                {
                    launch.Arguments.Add("--add-dir");
                    launch.Arguments.Add(editGate.DirectoryPath);
                }
                var process = _launcher.Start(launch);
                try { _connection = new AcpConnection(process, _logger); }
                catch { process.Dispose(); throw; }
                _connection.Completion.Observe();
                _connection.Notification += OnNotification;
                _connection.RequestHandler = SessionRequestAsync;
            }

            try
            {
                var init = await CallAsync("initialize", new JObject
                {
                    ["protocolVersion"] = 1,
                    ["clientCapabilities"] = new JObject(),
                    ["clientInfo"] = new JObject { ["name"] = "pomp", ["title"] = "POMP", ["version"] = typeof(AcpClient).Assembly.GetName().Version!.ToString() },
                }, token).ConfigureAwait(false);
                if (init["protocolVersion"]?.Type != JTokenType.Integer || init.GetLong("protocolVersion") != 1)
                    throw new InvalidOperationException(PompLanguage.Pick("Antigravity CLI가 ACP 버전 1을 지원하지 않아요.", "Antigravity CLI does not support ACP version 1."));

                var capabilities = init.GetObject("agentCapabilities");
                // Older ACP servers can ignore saved ask/deny rules even when a hook asks them to apply normal policy.
                if (mcp.EditGate != null && (!Version.TryParse(init.GetObject("agentInfo").GetString("version"), out var version) || version < new Version(1, 5, 30)))
                    throw new InvalidOperationException(PompLanguage.Pick(
                        "POMP 권한 모드를 사용하려면 Antigravity CLI를 1.5.30 이상으로 업데이트하세요.",
                        "Update Antigravity CLI to 1.5.30 or later to use POMP permission modes."));
                if (mcp.HasControls)
                {
                    var features = capabilities.GetObject("_meta").GetObject("antigravity");
                    var meta = new JObject { ["eagerMcpServers"] = new JArray(AcpMcpServer.Name) };
                    if (features.GetObject("systemPrompt").GetBool("append") == true)
                        meta["systemPrompt"] = new JObject { ["append"] = AcpControlTools.Instructions };
                    _sessionMeta = new JObject { ["antigravity"] = meta };
                }
                _canList = capabilities.GetObject("sessionCapabilities").GetObject("list") != null;
                _supportsResume = _canList && capabilities.GetBool("loadSession") == true;
                if (sessionId != null && !_supportsResume)
                {
                    if (!resumeIfAvailable) throw AcpRpcException.FromAgent(-32601);
                    sessionId = null;
                }
                var mcpCaps = capabilities.GetObject("mcpCapabilities");
                var mcpServers = new JArray(mcpServer);
                if (extraMcpServers != null)
                {
                    foreach (var extra in extraMcpServers(mcpCaps.GetBool("http") == true, mcpCaps.GetBool("sse") == true))
                    {
                        var extraName = extra.GetString("name");
                        if (!string.IsNullOrEmpty(extraName) && !string.Equals(extraName, AcpMcpServer.Name, StringComparison.OrdinalIgnoreCase))
                            mcpServers.Add(extra);
                    }
                }
                async Task BindAsync()
                {
                    try
                    {
                        await BindSessionAsync(sessionId, mcpServers, token).ConfigureAwait(false);
                        return;
                    }
                    catch (AcpRpcException error) when (sessionId != null && error.Code == -32002 && (resumeIfAvailable || (SessionMissing && replaceMissing?.Invoke() == true)))
                    {
                        // Only an in-place model switch may lose its cached CLI session, and a conversation one that never had a
                        // message. Any other history load stays strict. A disappearing session may already have sent partial updates.
                        token.ThrowIfCancellationRequested();
                        SessionId = string.Empty;
                        lock (_usageGate)
                        {
                            _configuration = new AcpConfiguration(null);
                            _usage = null;
                            Interlocked.Exchange(ref _contextRevision, 0);
                        }
                    }
                    await BindSessionAsync(null, mcpServers, token).ConfigureAwait(false);
                }
                try { await BindAsync().ConfigureAwait(false); }
                catch (AcpRpcException error) when (error.Code == -32000 && allowLogin &&
                    init.GetArray("authMethods")?.Children<JObject>().Any(a => a.GetString("id") == BrowserLogin &&
                        (a.GetString("type") ?? "agent") == "agent") == true)
                {
                    // agy opens the browser and persists its own credentials. No keys, codes or client-side login flow.
                    await CallAsync("authenticate", new JObject { ["methodId"] = BrowserLogin }, token, timeoutSeconds: 300).ConfigureAwait(false);
                    await BindAsync().ConfigureAwait(false);
                }
            }
            catch { Dispose(); throw; }
            if (!mcp.Discovered) _logger.Warn("Antigravity CLI opened the session without asking for POMP's tools.");
        }

        private async Task BindSessionAsync(string? sessionId, JArray mcpServers, CancellationToken token)
        {
            var args = new JObject { ["cwd"] = _root, ["mcpServers"] = mcpServers };
            if (_sessionMeta != null) args["_meta"] = _sessionMeta;
            if (sessionId != null)
            {
                // The tab manifest is not an authority for which workspace owns an agent session.
                await ReadSessionsAsync(sessionId, null, token).ConfigureAwait(false);
                args["sessionId"] = SessionId = sessionId;
            }
            else _earlyUpdates = new List<JObject>();

            try
            {
                await CallAsync(sessionId == null ? "session/new" : "session/load", args, token, BindResult, 120).ConfigureAwait(false);
                CanResume = sessionId != null;
            }
            finally { _earlyUpdates = null; }
        }

        private void BindResult(JToken value)
        {
            var result = AsObject(value);
            var id = result.GetString("sessionId");
            if (SessionId.Length == 0)
            {
                if (string.IsNullOrWhiteSpace(id)) throw InvalidResponse();
                SessionId = id!;
                // session/new does not tell us the ID until it returns. Replay only this session, in order.
                if (_earlyUpdates is { } early)
                    foreach (var args in early) DeliverUpdate(args);
                _earlyUpdates = null;
            }
            else if (id != null && id != SessionId) throw InvalidResponse();
            if (result["configOptions"] is JArray || (Model.Id == "default" && result["models"] is JObject))
                Configure(result, initial: true);
            ReadUsage(result);
        }

        private void Configure(JObject result, bool initial = false)
        {
            var next = new AcpConfiguration(result.GetArray("configOptions"), result);
            ApplyConfiguration(next, initial ? result : null);
        }

        private void ApplyConfiguration(AcpConfiguration next, JObject? session = null)
        {
            var initial = session != null;
            lock (_usageGate)
            {
                // session/new and session/load can emit usage before identifying their model.
                var changed = next.Model.Id != Model.Id && !(initial && Model.Id == "default");
                if (initial && session.GetObject("models").GetArray("availableModels") is JArray available)
                    foreach (var item in available.Children<JObject>())
                        if (item.GetString("modelId") is string id && AcpUsage.Window(item) is long limit)
                            (_modelWindows ??= new Dictionary<(string, string), long>())[(SessionId, id)] = limit;
                if (changed)
                {
                    if (Model.ContextWindow is long previous)
                        (_modelWindows ??= new Dictionary<(string, string), long>())[(SessionId, Model.Id)] = previous;
                    if (!next.Model.ContextWindow.HasValue && _modelWindows != null && _modelWindows.TryGetValue((SessionId, next.Model.Id), out var known))
                        next.SetWindow(known);
                }
                else if (Model.ContextWindow is long current && (initial || !next.Model.ContextWindow.HasValue)) next.SetWindow(current);
                _configuration = next;
                ResizeContext(changed);
            }
        }

        private void ResizeContext(bool invalidateMeasurement)
        {
            // Tokenization can change on a model switch. The old limit never follows the count.
            if (_usage is { } usage && ((invalidateMeasurement && usage.Estimated != true) || usage.ContextWindow != (Model.ContextWindow ?? 0)))
                _usage = AcpUsage.Snapshot(usage.Tokens, Model.ContextWindow ?? 0, invalidateMeasurement || usage.Estimated == true);
        }

        private void ReadUsage(JObject frame)
        {
            var usage = AcpUsage.Context(frame);
            var window = usage is { ContextWindow: > 0 } ? usage.ContextWindow :
                AcpUsage.Window(frame) ?? AcpUsage.Window(frame.GetObject("contextUsage")) ?? AcpUsage.Window(frame.GetObject("usage"));
            if (window == null && usage == null) return;
            lock (_usageGate)
            {
                if (window.HasValue) _configuration.SetWindow(window.Value);
                // agy announces the window with used:0 before its first inference, even on
                // restored conversations. It must not erase the transcript or a pending prompt.
                if (usage is { Tokens: > 0 })
                {
                    _usage = usage.ContextWindow == 0 && Model.ContextWindow is long capacity
                        ? AcpUsage.Snapshot(usage.Tokens, capacity, false) : usage;
                    Interlocked.Increment(ref _contextRevision);
                }
                else ResizeContext(invalidateMeasurement: false);
            }
        }

        // A real update supersedes all text estimates from this turn, even if a subsequent
        // config change resized the snapshot. A capacity announcement alone does not.
        internal void EstimateContext(long revision, long additionalTokens)
        {
            lock (_usageGate)
            {
                if (additionalTokens > 0 && revision == _contextRevision)
                    _usage = AcpUsage.Snapshot((_usage?.Tokens ?? 0) + additionalTokens, Model.ContextWindow ?? 0, true);
            }
        }

        internal void ResumeContext(string? model, ContextUsagePayload? previous)
        {
            if (previous == null) return;
            lock (_usageGate)
            {
                if (_usage != null) return;
                if (model == Model.Id && Model.ContextWindow == null && previous.ContextWindow > 0)
                    _configuration.SetWindow(previous.ContextWindow);
                // This is a cached count from a previous process, not a new measurement of the loaded session.
                _usage = AcpUsage.Snapshot(previous.Tokens, Model.ContextWindow ?? 0, true);
            }
        }

        private void OnNotification(JObject frame)
        {
            if (frame.GetString("method") != "session/update" || frame["params"] is not JObject args ||
                args["update"] is not JObject || string.IsNullOrWhiteSpace(args.GetString("sessionId"))) return;
            if (_earlyUpdates is { } early) early.Add(args);
            else DeliverUpdate(args);
        }

        private void DeliverUpdate(JObject args)
        {
            if (args.GetString("sessionId") != SessionId) return;
            var update = (JObject)args["update"]!;
            var type = update.GetString("sessionUpdate");
            if (type == "current_model_update" && update["configOptions"] is not JArray)
            {
                var next = _configuration.ForModel(update.GetString("currentModelId"));
                if (next == null) return; // never attach an unknown model's window to the current one
                if (next != _configuration) ApplyConfiguration(next);
            }
            else if ((type is "config_option_update" or "current_model_update") && update["configOptions"] is JArray) Configure(update);
            if (type is "usage_update" or "config_option_update" or "current_model_update") ReadUsage(update);
            Update?.Invoke(update);
        }

        public async Task<JArray> WorkspaceSessionsAsync(CancellationToken token)
        {
            var sessions = new JArray();
            await ReadSessionsAsync(null, sessions, token).ConfigureAwait(false);
            return sessions;
        }

        private async Task ReadSessionsAsync(string? findId, JArray? sessions, CancellationToken token)
        {
            if (!_canList) throw AcpRpcException.FromAgent(-32601);
            var cursors = new HashSet<string>(StringComparer.Ordinal);
            string? cursor = null;
            var missing = true;
            do
            {
                var args = new JObject { ["cwd"] = _root };
                if (cursor != null) args["cursor"] = cursor;
                var page = await CallAsync("session/list", args, token).ConfigureAwait(false);
                if (page["sessions"] is not JArray rows) throw InvalidResponse();
                foreach (var item in rows)
                {
                    var row = item as JObject;
                    var id = row.GetString("sessionId");
                    if (!string.IsNullOrWhiteSpace(id) && findId != null && id != findId) continue;
                    // The session itself, perhaps of another workspace, or a row that could be it.
                    missing = false;
                    if (row == null || string.IsNullOrWhiteSpace(id)) continue;
                    var cwd = row.GetString("cwd");
                    if (cwd == null) continue;
                    string normalized;
                    try { normalized = new PathGuard(cwd).Root; }
                    catch (ArgumentException) { continue; }
                    if (!string.Equals(_root, normalized, Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) continue;
                    if (findId != null)
                    {
                        // session/load and model configuration can themselves advance updatedAt.
                        BeforeLoadUtc = (RecentSessionStore.TimestampUtc(row["createdAt"]), RecentSessionStore.TimestampUtc(row["updatedAt"]),
                            RecentSessionStore.TimestampUtc(row["lastMessageAt"]));
                        return;
                    }
                    sessions!.Add(row);
                }
                // An unreadable continuation is not evidence that the requested session is absent.
                if (page["nextCursor"] is JToken next && next.Type != JTokenType.Null && next.Type != JTokenType.String)
                    throw InvalidResponse();
                cursor = page.GetString("nextCursor");
                if (string.IsNullOrEmpty(cursor)) break;
                if (!cursors.Add(cursor!)) throw InvalidResponse();
            }
            while (true);
            if (findId == null) return;
            SessionMissing = missing;
            throw AcpRpcException.FromAgent(-32002);
        }

        public Task SetModelAsync(string id, CancellationToken token) => SetOptionAsync("model", id, token);
        public Task SetThinkingAsync(string level, CancellationToken token) => SetOptionAsync("thought_level", level, token);

        /// <summary>Selects each model in turn to read its efforts. Only for a session that is discarded afterwards; no prompt is sent.</summary>
        internal async Task<JArray> ReadAllThinkingLevelsAsync(CancellationToken token)
        {
            var rows = (JArray)Models.DeepClone();
            foreach (var row in rows.Children<JObject>().Where(row => row["thinkingLevels"] == null))
            {
                try
                {
                    await SetModelAsync(row.GetString("id")!, token).ConfigureAwait(false);
                    row["thinkingLevels"] = ThinkingLevels.DeepClone();
                }
                catch (AcpRpcException ex) when (ex.Code != -32000)
                {
                    // One refused model stays unknown; the others can still be read.
                }
            }
            return rows;
        }

        private async Task SetOptionAsync(string id, string value, CancellationToken token)
        {
            // Changing the model can replace the entire set of effort options. Validate after the prior response.
            await _configure.WaitAsync(token).ConfigureAwait(false);
            try
            {
                var args = new JObject { ["sessionId"] = SessionId, ["configId"] = id, ["value"] = _configuration.WireValue(id, value) };
                await CallAsync("session/set_config_option", args, token, result =>
                {
                    var response = AsObject(result);
                    if (response.GetArray("configOptions") == null) throw InvalidResponse();
                    Configure(response);
                    ReadUsage(response);
                    var applied = id == "model" ? Model.Id : id == "mode" ? Mode : Thinking;
                    if (!string.Equals(applied, value, id == "thought_level" ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                        throw AcpRpcException.FromAgent(-32602);
                }).ConfigureAwait(false);
            }
            finally { _configure.Release(); }
        }

        /// <param name="submitted">Runs once the prompt is on its way to the CLI: what fails or stops before it, the CLI never saw.</param>
        public async Task<JObject> PromptAsync(JArray content, CancellationToken token, Action<JObject>? completed = null, Action? submitted = null)
        {
            // A new or restored session can inherit CLI auto/accept-edits/plan. Always normalize to default
            // so the per-call POMP permission hook governs every tool call uniformly.
            if (Mode != "default") await SetOptionAsync("mode", "default", token).ConfigureAwait(false);
            Turn turn;
            Task<JToken> prompt;
            lock (_gate)
            {
                token.ThrowIfCancellationRequested();
                var connection = Connection;
                if (_turn == null)
                {
                    _turn = new Turn();
                    // AcpConnection captures the handler on the reader before dispatching. A delayed permission
                    // from an old turn must never be presented as a request from a subsequent turn.
                    var permissions = _turn.Permissions.Token;
                    connection.RequestHandler = (method, args, ct) => RequestAsync(method, args, ct, permissions);
                }
                turn = _turn;
                if (turn.Drain != null) throw new OperationCanceledException();
                // The caller can stop waiting, but keep the RPC pending until the agent has finished cancelling.
                prompt = connection.CallAsync("session/prompt", new JObject { ["sessionId"] = SessionId, ["prompt"] = content },
                    CancellationToken.None, result =>
                    {
                        // Capture usage in wire order, even when cancellation drains the final reply.
                        var response = AsObject(result);
                        ReadUsage(response);
                        completed?.Invoke(response);
                    });
                turn.Prompts.Add(prompt);
                CanResume = _supportsResume;
            }
            try
            {
                // A CLI that has already ended faults the call at once.
                if (!prompt.IsFaulted) submitted?.Invoke();
                return AsObject(await prompt.WithCancellation(token).ConfigureAwait(false));
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                await CancelTurnAsync(turn).ConfigureAwait(false);
                throw;
            }
            finally
            {
                bool finished;
                lock (_gate)
                {
                    turn.Prompts.Remove(prompt);
                    finished = turn.Prompts.Count == 0;
                    if (finished)
                    {
                        _turn = null;
                        Connection.RequestHandler = SessionRequestAsync;
                    }
                }
                if (finished)
                {
                    turn.CancelPermissions();
                    turn.Permissions.Dispose();
                }
            }
        }

        private async Task CancelTurnAsync(Turn turn)
        {
            bool first;
            lock (_gate)
            {
                first = turn.Drain == null;
                if (first)
                {
                    var cancel = Connection.NotifyAsync("session/cancel", new JObject { ["sessionId"] = SessionId }, CancellationToken.None);
                    turn.Drain = Task.WhenAll(cancel, Task.WhenAll(turn.Prompts));
                    turn.Drain.Observe();
                }
            }
            if (first) turn.CancelPermissions();
            if (!await AsyncUtil.WaitForAsync(turn.Drain!, TimeSpan.FromSeconds(5)).ConfigureAwait(false))
                Connection.Abort(new TimeoutException(PompLanguage.Pick("Antigravity CLI가 취소 요청에 응답하지 않았어요.", "Antigravity CLI did not respond to cancellation.")));
        }

        private Task<JToken> SessionRequestAsync(string method, JObject args, CancellationToken request) =>
            RequestAsync(method, args, request, CancellationToken.None);

        private async Task<JToken> RequestAsync(string method, JObject args, CancellationToken request, CancellationToken turn)
        {
            if (method != "session/request_permission") throw new AcpRpcException(-32601, "Method not found.");
            var ask = Permission;
            if (ask != null && !turn.IsCancellationRequested && SessionId.Length != 0 && args.GetString("sessionId") == SessionId &&
                args["toolCall"] is JObject && args["options"] is JArray options)
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(request, turn);
                try
                {
                    var answer = ask(args, linked.Token);
                    answer.Observe();
                    var result = await answer.WithCancellation(linked.Token).ConfigureAwait(false);
                    if (!linked.IsCancellationRequested && result is JObject obj && obj["outcome"] is JObject outcome &&
                        outcome.GetString("outcome") == "selected" && outcome.GetString("optionId") is string selected &&
                        selected.Length > 0 && options.Children<JObject>().Count(o => o.GetString("optionId") == selected) == 1) return result;
                }
                catch (OperationCanceledException) { }
                catch (Exception) { _logger.Warn("ACP permission handler failed."); }
            }
            return new JObject { ["outcome"] = new JObject { ["outcome"] = "cancelled" } };
        }

        private async Task<JObject> CallAsync(string method, JObject args, CancellationToken token, Action<JToken>? onResult = null, int timeoutSeconds = 30)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
            try
            {
                return AsObject(await Connection.CallAsync(method, args, deadline.Token, onResult).ConfigureAwait(false));
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested && deadline.IsCancellationRequested)
            {
                throw new TimeoutException(PompLanguage.Pick("Antigravity CLI가 제시간에 응답하지 않았어요.", "Antigravity CLI did not respond in time."));
            }
        }

        private static JObject AsObject(JToken value) => value as JObject ?? throw InvalidResponse();
        private static IOException InvalidResponse() => new IOException(PompLanguage.Pick(
            "Antigravity CLI에서 잘못된 ACP 응답을 보냈어요.", "Antigravity CLI returned an invalid ACP response."));

        public void Dispose()
        {
            lock (_gate) _disposed = true;
            _connection?.Dispose();
        }

        private sealed class Turn
        {
            public readonly List<Task<JToken>> Prompts = new List<Task<JToken>>();
            public readonly CancellationTokenSource Permissions = new CancellationTokenSource();
            public Task? Drain;

            public void CancelPermissions()
            {
                try { Permissions.Cancel(); }
                catch (AggregateException) { /* A UI callback must not prevent cancellation. */ }
            }
        }
    }
}
