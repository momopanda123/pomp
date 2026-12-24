// From the repository root: set POMP_TEST_ENGINE to the pinned omp.exe, then dotnet run --project tests/AgentRoles -- --problem-engine.
// Real conversation host, engine and POMP extension; only the desktop and the model endpoint are supplied by the test.
using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Pomp.Diagnostics;
using Pomp.Features;
using Pomp.Hosting;
using Pomp.Tools;
using Pomp.Ui;

internal sealed class ProblemEngineIntegration : IUiChannel, IPompLogger
{
    private const int Requests = 4;
    private readonly UiInbox inbox = new UiInbox();
    private readonly ConcurrentQueue<string> warnings = new ConcurrentQueue<string>();
    public bool IsReady => true;
    public event EventHandler<UiMessage>? MessageReceived;
    public void Log(PompLogLevel level, string message, Exception? exception = null)
    {
        if (level >= PompLogLevel.Warning) warnings.Enqueue(message + " " + exception?.Message);
    }
    public Task PostAsync(UiMessage message, CancellationToken cancellationToken = default)
    {
        inbox.Add(message);
        return Task.CompletedTask;
    }

    private void Send(string type, object payload) => MessageReceived?.Invoke(this, new UiMessage(type, payload));

    private JObject Receive(string type, Func<JObject, bool> match) =>
        inbox.Take(type, match, 120000) ?? throw new TimeoutException("No matching " + type + ". Warnings: " + string.Join(" | ", warnings));

    internal static void Run(string root)
    {
        if (Environment.GetEnvironmentVariable("POMP_TEST_ENGINE") is not string engine) throw new InvalidOperationException("Set POMP_TEST_ENGINE to the pinned omp.exe.");
        var workspace = Directory.CreateDirectory(Path.Combine(root, "work")).FullName;
        var home = Directory.CreateDirectory(Path.Combine(root, "home")).FullName;
        var env = new OfflineKnowledgeHost(workspace, Path.Combine(root, "data"));
        NativePipelineIntegration.InstallBundle(env.ExtensionDirectory, Path.GetFullPath(engine));

        using var server = new HttpListener();
        var asked = new ConcurrentQueue<string>();
        var address = Serve(server, asked);
        var provider = new ProviderCredentialStore(env.DataDirectory, NullPompLogger.Instance).SaveLocalServer(null, "Proof", address, null);
        var page = new ProblemEngineIntegration();
        var options = new PompSessionOptions { UserHome = home, UserTeamsDirectory = Path.Combine(root, "teams"), AntigravityCliLocator = () => null };
        // The virus scanner checks this new copy of the engine first. Wait as long as the host does (PompSessionOptions.EngineStartTimeout), and a little more.
        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120)))
        using (var host = new PompConversationHost(new KnowledgeGuardChecks.Approver(), env, env, page, () => new CustomToolRegistry(),
            new NativePipelineIntegration.OfflineLauncher(home, provider + "/local-test"), options))
        {
            host.AttachUi(page);
            page.Send(UiMessageTypes.UiReady, new { });
            host.EnsureStartedAsync(timeout.Token).GetAwaiter().GetResult();
            var source = host.ActiveSession;
            source.WaitForConversationAsync(timeout.Token).GetAwaiter().GetResult();
            string target = "";
            for (var i = 0; i < Requests; i++)
            {
                var requestId = "solve-" + i;
                page.Send(UiMessageTypes.ProblemsCommand, new { requestId, action = "solve", root = workspace, sessionId = source.ConversationId, agent = "developer",
                    provider, modelId = "local-test", text = "PROOF-" + i });
                var reply = page.Receive(UiMessageTypes.ProblemsReply, p => (string?)p["requestId"] == requestId);
                if ((bool?)reply["ok"] != true) throw new InvalidOperationException("Problem request " + i + " failed: " + reply + " " + string.Join(" | ", page.warnings));
                target = (string)reply["sessionId"]!;
            }
            Expect(asked, Enumerable.Range(0, Requests).Select(i => "PROOF-" + i).ToArray());

            // A retry also applies the agent to its new branch and then sends at once, on an engine that has been running for a while.
            page.Send(UiMessageTypes.ConversationTab, new { requestId = "open", action = "activate", sessionId = target });
            page.Receive(UiMessageTypes.SessionNewResult, p => (string?)p["requestId"] == "open" && (string?)p["status"] == "completed");
            var last = "PROOF-" + (Requests - 1);
            for (var i = 0; i < Requests; i++)
            {
                var session = host.ActiveSession.ConversationId;
                var bubble = page.Receive(UiMessageTypes.ChatMessageTarget, p => (string?)p["sessionId"] == session && (string?)p["role"] == "user" && (bool?)p["canRetry"] == true && p["entryId"] != null);
                JObject reply; var clock = Stopwatch.StartNew(); var attempt = 0;
                do
                {
                    // Right after an answer the engine may still be busy. That refusal comes before the branch: the user presses again.
                    if (attempt > 0) Thread.Sleep(500);
                    var requestId = "retry-" + i + "-" + attempt++;
                    page.Send(UiMessageTypes.ChatMessageAction, new { requestId, action = "retry", sessionId = session, role = "user", bubbleId = (string?)bubble["bubbleId"], entryId = (string?)bubble["entryId"] });
                    reply = page.Receive(UiMessageTypes.ChatMessageActionResult, p => (string?)p["requestId"] == requestId);
                }
                while ((bool?)reply["ok"] != true && host.ActiveSession.ConversationId == session && clock.ElapsedMilliseconds < 15000);
                if ((bool?)reply["ok"] != true) throw new InvalidOperationException("Retry " + i + " failed: " + reply + " " + string.Join(" | ", page.warnings));
                if (host.ActiveSession.ConversationId == session) throw new InvalidOperationException("The retry stayed in the original conversation.");
                Expect(asked, last);
            }
            host.ActiveSession.Bridge.StopAsync(false, CancellationToken.None).GetAwaiter().GetResult();
        }
        server.Stop();
        // An engine that is just exiting still holds its executable, which Program deletes with the sandbox.
        var copy = Path.Combine(env.ExtensionDirectory, "omp", "omp.exe");
        SpinWait.SpinUntil(() => { try { File.Delete(copy); return true; } catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { Thread.Sleep(200); return false; } }, 15000);
        Console.WriteLine($"PASS: {Requests} problem requests and {Requests} branch retries reached the model through the real engine.");
    }

    private static void Expect(ConcurrentQueue<string> asked, params string[] expected)
    {
        SpinWait.SpinUntil(() => asked.Count >= expected.Length, 30000);
        var actual = asked.ToArray();
        while (asked.TryDequeue(out _)) { }
        if (!actual.OrderBy(x => x).SequenceEqual(expected.OrderBy(x => x)))
            throw new InvalidOperationException("The model received [" + string.Join(", ", actual) + "], expected [" + string.Join(", ", expected) + "].");
    }

    /// <summary>An OpenAI-compatible endpoint; <paramref name="asked"/> gets the newest marker of each chat turn's messages.</summary>
    private static string Serve(HttpListener server, ConcurrentQueue<string> asked)
    {
        var free = new TcpListener(IPAddress.Loopback, 0);
        free.Start(); var port = ((IPEndPoint)free.LocalEndpoint).Port; free.Stop();
        server.Prefixes.Add($"http://127.0.0.1:{port}/");
        server.Start();
        Task.Run(async () =>
        {
            while (server.IsListening)
            {
                HttpListenerContext context;
                try { context = await server.GetContextAsync().ConfigureAwait(false); }
                catch (Exception ex) when (ex is HttpListenerException || ex is ObjectDisposedException) { return; }
                try
                {
                    string answer;
                    var path = context.Request.Url!.AbsolutePath;
                    if (path != "/v1/models" && path != "/v1/chat/completions")
                    {
                        // The engine also probes for other kinds of local servers.
                        context.Response.StatusCode = 404;
                        context.Response.Close();
                        continue;
                    }
                    if (path == "/v1/models")
                    {
                        context.Response.ContentType = "application/json";
                        answer = "{\"data\":[{\"id\":\"local-test\",\"context_length\":65536,\"max_output_tokens\":4096}]}";
                    }
                    else
                    {
                        using var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8);
                        var body = JObject.Parse(await reader.ReadToEndAsync().ConfigureAwait(false));
                        // POMP adds its own context messages after the user's, so the newest marker is the turn's request.
                        var markers = System.Text.RegularExpressions.Regex.Matches(body["messages"]!.ToString(), @"PROOF-\d+").Cast<System.Text.RegularExpressions.Match>().ToList();
                        // Requests without tools are titles and other helpers, not the agent's turn.
                        if (body["tools"] is JArray { Count: > 0 }) asked.Enqueue(markers.LastOrDefault()?.Value ?? "no marker");
                        context.Response.ContentType = "text/event-stream";
                        answer = "data: {\"id\":\"x\",\"object\":\"chat.completion.chunk\",\"model\":\"local-test\",\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\",\"content\":\"done\"},\"finish_reason\":null}]}\n\n" +
                            "data: {\"id\":\"x\",\"object\":\"chat.completion.chunk\",\"model\":\"local-test\",\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n";
                    }
                    var bytes = Encoding.UTF8.GetBytes(answer);
                    context.Response.OutputStream.Write(bytes, 0, bytes.Length);
                    context.Response.Close();
                }
                catch (Exception ex) when (ex is HttpListenerException || ex is IOException || ex is ObjectDisposedException) { /* The engine closed the request. */ }
                catch (Exception ex) { asked.Enqueue(ex.GetType().Name + ": " + ex.Message); }
            }
        });
        return $"http://127.0.0.1:{port}/v1";
    }
}
