// The connections that need another party, run for real on this PC: omp's sign-in and sign-out in an empty home, model sharing through
// omp's gateway, and a messenger whose Bot API server is a local stand-in. From the repository root: set POMP_TEST_ENGINE to an installed
// official omp that is signed in to a provider, then dotnet run --project tests/AgentRoles -- --live-connections.
// POMP's own data stays in the test's folder; model sharing and the messenger's answer use the signed-in account for a few words.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Pomp.Bridge;
using Pomp.Diagnostics;
using Pomp.Adapters;
using Pomp.Features.ModelShare;
using Pomp.Hosting;
using Pomp.Tools;
using Pomp.Ui;

internal static class LiveConnectionChecks
{
    private static readonly TimeSpan Patience = TimeSpan.FromMinutes(3);

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("LiveConnectionChecks failed: " + message);
    }

    internal static void Run(string root, string? only)
    {
        var engine = Environment.GetEnvironmentVariable("POMP_TEST_ENGINE") ?? throw new InvalidOperationException("Set POMP_TEST_ENGINE to an installed official omp.");
        if (only is null or "login") SignInAndOut(Path.Combine(root, "sign-in"), engine);
        if (only is null or "share") ShareModels(Path.Combine(root, "share")).GetAwaiter().GetResult();
        if (only is null or "messenger") Messenger(Path.Combine(root, "messenger"), engine);
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try { return ((IPEndPoint)listener.LocalEndpoint).Port; }
        finally { listener.Stop(); }
    }

    private sealed class Page : IUiChannel
    {
        private readonly object gate = new object();
        private readonly List<UiMessage> messages = new List<UiMessage>();
        public bool IsReady => true;
        public event EventHandler<UiMessage>? MessageReceived;
        public Task PostAsync(UiMessage message, CancellationToken cancellationToken = default)
        {
            lock (gate) { messages.Add(new UiMessage(message.Type, message.Payload?.DeepClone(), message.Id)); Monitor.PulseAll(gate); }
            return Task.CompletedTask;
        }
        internal int Mark { get { lock (gate) return messages.Count; } }
        internal void Send(string type, JObject payload) => MessageReceived?.Invoke(this, new UiMessage(type, payload));
        internal JObject WaitFor(int from, string type, Func<JObject, bool> match, string label)
        {
            var end = DateTime.UtcNow + Patience;
            lock (gate)
                while (true)
                {
                    foreach (var message in messages.Skip(from)) if (message.Type == type && message.Payload is JObject p && match(p)) return p;
                    var left = end - DateTime.UtcNow;
                    if (left <= TimeSpan.Zero || !Monitor.Wait(gate, left))
                        throw new TimeoutException(label + ". Last: " + string.Join("\n", messages.Where(m => m.Type == type).Skip(from).Select(m => m.Payload?.ToString(Newtonsoft.Json.Formatting.None)).Reverse().Take(2)));
                }
        }
    }

    // ---- sign-in and sign-out ------------------------------------------------------------------------------------------------

    /// <summary>omp in a home of its own: it neither sees nor changes the user's accounts.</summary>
    private sealed class EmptyHome(string home) : IOmpProcessLauncher
    {
        public IOmpProcess Start(OmpLaunchOptions launch)
        {
            var env = launch.Environment;
            env["HOME"] = env["USERPROFILE"] = home;
            env["OMP_AGENT_DIR"] = env["PI_CODING_AGENT_DIR"] = Directory.CreateDirectory(Path.Combine(home, ".omp", "agent")).FullName;
            foreach (string key in Environment.GetEnvironmentVariables().Keys)
                if (key.EndsWith("_API_KEY", StringComparison.OrdinalIgnoreCase)) env[key] = "";
            env["OMP_SKIP_SETUP"] = "1";
            return new SystemOmpProcessLauncher().Start(launch);
        }
    }

    private static void SignInAndOut(string root, string engine)
    {
        var home = Directory.CreateDirectory(Path.Combine(root, "home")).FullName;
        var host = new OfflineKnowledgeHost(Directory.CreateDirectory(Path.Combine(root, "work")).FullName, Path.Combine(root, "data"));
        NativePipelineIntegration.InstallBundle(host.ExtensionDirectory, engine);
        var opened = new ConcurrentQueue<string>();
        var page = new Page();
        var options = new PompSessionOptions { UserHome = home, UserTeamsDirectory = Path.Combine(root, "teams"), AntigravityCliLocator = () => null, OpenUrl = opened.Enqueue };
        using var session = new PompSession(new KnowledgeGuardChecks.Approver(), host, host, new CustomToolRegistry(), NullPompLogger.Instance, new EmptyHome(home), options);
        session.AttachUi(page);
        JObject Command(string action, string? provider = null, JObject? more = null)
        {
            var request = more ?? new JObject();
            request["requestId"] = Guid.NewGuid().ToString("N");
            request["action"] = action;
            if (provider != null) request["provider"] = provider;
            var from = page.Mark;
            page.Send(UiMessageTypes.SetupCommand, request);
            var state = page.WaitFor(from, UiMessageTypes.SetupState, p => (string?)p["requestId"] == (string?)request["requestId"], action);
            Check(string.IsNullOrEmpty((string?)state["error"]), action + ": " + state["error"]);
            return state;
        }
        JObject Login(int from, Func<JObject, bool> match, string label) =>
            (JObject)page.WaitFor(from, UiMessageTypes.SetupState, p => p["login"] is JObject login && match(login), label)["login"]!;
        bool SignedIn(JObject state, string provider) => state["providers"]!.Any(p => (string?)p["id"] == provider && (bool?)p["authenticated"] == true);

        var listed = Command("listProviders");
        Check(listed["providers"]!.Any() && listed["providers"]!.All(p => (bool?)p["authenticated"] != true), "the empty home is signed in somewhere: " + listed["providers"]);

        // The browser sign-in, up to the page the user would see; then cancelled.
        var mark = page.Mark;
        Command("login", "anthropic");
        var waiting = Login(mark, l => l["url"]?.Type == JTokenType.String, "the sign-in address");
        Check(SpinWait.SpinUntil(() => !opened.IsEmpty, 10000), "the browser was not sent to the sign-in page: " + waiting);
        opened.TryPeek(out var address);
        // omp hands out a short local address that forwards to the provider.
        var signInPage = new Uri(address);
        if (signInPage.IsLoopback)
        {
            using var handler = new HttpClientHandler { AllowAutoRedirect = false };
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
            using var forward = http.GetAsync(signInPage).GetAwaiter().GetResult();
            Check(forward.Headers.Location != null, "the local sign-in address does not forward: " + (int)forward.StatusCode);
            signInPage = forward.Headers.Location!;
        }
        Check(signInPage.Scheme == "https" && !signInPage.IsLoopback, "not a provider's page: " + signInPage.Host);
        Console.WriteLine("  sign-in page: " + signInPage.Host + signInPage.AbsolutePath);
        mark = page.Mark;
        Command("cancelLogin");
        Login(mark, l => (string?)l["state"] is not "running", "the cancelled sign-in");

        // A sign-in that ends in a stored account: a local server's key is not checked online, so a made-up one completes it.
        var provider = new[] { "vllm", "lm-studio", "litellm", "ollama" }.FirstOrDefault(id => listed["providers"]!.Any(p => (string?)p["id"] == id));
        Check(provider != null, "no provider with an unchecked key: " + string.Join(", ", listed["providers"]!.Select(p => (string?)p["id"])));
        mark = page.Mark;
        Command("login", provider);
        var answered = new HashSet<string>();
        JObject step;
        while (true)
        {
            step = Login(mark, l => l["prompt"] is JObject p && !answered.Contains((string)p["id"]!) || (string?)l["state"] is not "running", "the key prompt");
            if (step["prompt"] is not JObject prompt) break;
            answered.Add((string)prompt["id"]!);
            Command("answerPrompt", provider, new JObject { ["promptId"] = prompt["id"], ["value"] = "made-up-key" });
        }
        Check(answered.Count > 0 && (string?)step["state"] == "succeeded", provider + " sign-in: " + step);
        Check(SignedIn(Command("listProviders"), provider!), "the stored sign-in is not listed");
        Command("logout", provider);
        Check(!SignedIn(Command("listProviders"), provider!), "the account is still signed in after signing out");
        Console.WriteLine("PASS: sign-in opens the provider's page and can be cancelled; a stored sign-in (" + provider + ") is listed and signing out removes it.");
    }

    // ---- model sharing -------------------------------------------------------------------------------------------------------

    private sealed class Certificates : IModelShareCertificateFactory
    {
        public byte[] CreatePfx(string commonName, IReadOnlyList<string> dnsNames, IReadOnlyList<IPAddress> ipAddresses, TimeSpan validity, string password)
        {
            using var key = RSA.Create(2048);
            var request = new CertificateRequest("CN=" + commonName, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var names = new SubjectAlternativeNameBuilder();
            foreach (var name in dnsNames) names.AddDnsName(name);
            foreach (var address in ipAddresses) names.AddIpAddress(address);
            request.CertificateExtensions.Add(names.Build());
            using var created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.Add(validity));
            return created.Export(X509ContentType.Pfx, password);
        }
    }

    private static async Task ShareModels(string root)
    {
        var host = new OfflineKnowledgeHost(Directory.CreateDirectory(Path.Combine(root, "work")).FullName, Path.Combine(root, "data"));
        using var service = new ModelShareService(host, new KnowledgeGuardChecks.Approver(), new SystemOmpProcessLauncher(), new Certificates(), NullPompLogger.Instance);
        var port = FreePort();
        await service.ConfigureAsync("127.0.0.1", port, CancellationToken.None);
        await service.SetEnabledAsync(true, CancellationToken.None);
        Check(SpinWait.SpinUntil(() => (string?)service.State()["state"] is "on" or "failed", Patience) && (string?)service.State()["state"] == "on", "sharing did not start: " + service.State());
        var code = (string)service.State()["code"]!["code"]!;
        var address = "127.0.0.1:" + port;
        string? refusal = null;
        try { await SharedModelConnector.ConnectAsync(address, new string(code.Select(c => c == '-' ? c : 'A').ToArray()), CancellationToken.None); }
        catch (Exception ex) { refusal = ex.Message; }
        Check(refusal != null, "a wrong code was accepted");

        var connection = await SharedModelConnector.ConnectAsync(address, code, CancellationToken.None);
        var pinned = new X509Certificate2(Encoding.ASCII.GetBytes(connection.CertificatePem)).Thumbprint;
        using var handler = new HttpClientHandler { ServerCertificateCustomValidationCallback = (_, certificate, _, _) => certificate?.Thumbprint == pinned };
        using var http = new HttpClient(handler) { Timeout = Patience };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", connection.Token);
        var models = JObject.Parse(await http.GetStringAsync(connection.Url + "/models"))["data"]!.Select(m => (string)m["id"]!).ToList();
        Check(models.Count > 0, "no shared model");
        var model = Environment.GetEnvironmentVariable("POMP_TEST_SHARED_MODEL") ?? models.FirstOrDefault(m => m.Contains("sonnet-5-6")) ?? models.First();
        var reply = await http.PostAsync(connection.Url + "/chat/completions", new StringContent(new JObject
        {
            ["model"] = model, ["messages"] = new JArray(new JObject { ["role"] = "user", ["content"] = "Reply with exactly: SHARED-OK" }),
        }.ToString(), Encoding.UTF8, "application/json"));
        var answer = await reply.Content.ReadAsStringAsync();
        Check(reply.IsSuccessStatusCode && answer.Contains("SHARED-OK"), model + " answered " + (int)reply.StatusCode + ": " + answer.Substring(0, Math.Min(400, answer.Length)));

        service.Revoke((string)service.State()["clients"]!.Single()["name"]!);
        var status = 0;
        for (var i = 0; i < 25 && status != 401; i++)
        {
            await Task.Delay(1000);
            using var probe = await http.GetAsync(connection.Url + "/models");
            status = (int)probe.StatusCode;
        }
        Check(status == 401, "a removed PC still reaches the models: " + status);
        await service.SetEnabledAsync(false, CancellationToken.None);
        var closed = false;
        try { using var client = new TcpClient(); await client.ConnectAsync("127.0.0.1", port); }
        catch (SocketException) { closed = true; }
        Check(closed, "sharing that is off still listens");
        Console.WriteLine($"PASS: {models.Count} models shared; a wrong code is refused, {model} answered through the connection, and a removed PC gets 401.");
    }

    // ---- messenger -----------------------------------------------------------------------------------------------------------

    private sealed class BotServer : IDisposable
    {
        private readonly HttpListener listener = new HttpListener();
        private readonly BlockingCollection<JObject> updates = new BlockingCollection<JObject>();
        private readonly object gate = new object();
        private readonly List<string> sent = new List<string>();
        private int next = 100;
        internal readonly string Url;

        internal BotServer()
        {
            Url = "http://localhost:" + FreePort();
            listener.Prefixes.Add(Url + "/");
            listener.Start();
            Task.Run(async () =>
            {
                while (listener.IsListening)
                {
                    HttpListenerContext context;
                    try { context = await listener.GetContextAsync(); }
                    catch (Exception) { return; }
                    _ = Task.Run(() => { try { Answer(context); } catch (Exception) { } });
                }
            });
        }

        private void Answer(HttpListenerContext context)
        {
            var body = new StreamReader(context.Request.InputStream, Encoding.UTF8).ReadToEnd();
            var fields = body.StartsWith("{", StringComparison.Ordinal) ? JObject.Parse(body) : new JObject();
            JToken result = true;
            switch (context.Request.Url!.AbsolutePath.Split('/').Last())
            {
                case "getMe": result = new JObject { ["id"] = 1, ["is_bot"] = true, ["username"] = "pomp_check_bot" }; break;
                case "getWebhookInfo": result = new JObject { ["url"] = "" }; break;
                case "getUpdates": result = updates.TryTake(out var update, 1000) ? new JArray(update) : new JArray(); break;
                case "sendMessage" or "editMessageText":
                    lock (gate) { sent.Add((string?)fields["text"] ?? ""); Monitor.PulseAll(gate); }
                    result = new JObject { ["message_id"] = Interlocked.Increment(ref next), ["chat"] = new JObject { ["id"] = 7, ["type"] = "private" } };
                    break;
            }
            var bytes = Encoding.UTF8.GetBytes(new JObject { ["ok"] = true, ["result"] = result }.ToString());
            context.Response.ContentType = "application/json";
            context.Response.OutputStream.Write(bytes, 0, bytes.Length);
            context.Response.Close();
        }

        internal void Say(string text, int user = 7)
        {
            var id = Interlocked.Increment(ref next);
            var message = new JObject
            {
                ["message_id"] = id, ["date"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), ["text"] = text,
                ["chat"] = new JObject { ["id"] = user, ["type"] = "private", ["first_name"] = "Tester" },
                ["from"] = new JObject { ["id"] = user, ["first_name"] = "Tester", ["username"] = "tester" + user },
            };
            if (text.StartsWith("/", StringComparison.Ordinal))
                message["entities"] = new JArray(new JObject { ["type"] = "bot_command", ["offset"] = 0, ["length"] = text.Split(' ')[0].Length });
            updates.Add(new JObject { ["update_id"] = id, ["message"] = message });
        }

        internal int Mark { get { lock (gate) return sent.Count; } }
        internal string[] Since(int from) { lock (gate) return sent.Skip(from).ToArray(); }

        internal string Heard(int from, Func<string, bool> match, string label)
        {
            var end = DateTime.UtcNow + Patience;
            lock (gate)
                while (true)
                {
                    if (sent.Skip(from).FirstOrDefault(match) is string text) return text;
                    var left = end - DateTime.UtcNow;
                    if (left <= TimeSpan.Zero || !Monitor.Wait(gate, left)) throw new TimeoutException(label + ". Sent: " + string.Join(" | ", sent.Skip(from)));
                }
        }

        public void Dispose() => listener.Close();
    }

    private static void Messenger(string root, string engine)
    {
        using var bot = new BotServer();
        var workspace = Directory.CreateDirectory(Path.Combine(root, "work")).FullName;
        var host = new OfflineKnowledgeHost(workspace, Path.Combine(root, "data"));
        NativePipelineIntegration.InstallBundle(host.ExtensionDirectory, engine);
        var page = new Page();
        var options = new PompSessionOptions { UserTeamsDirectory = Path.Combine(root, "teams"), AntigravityCliLocator = () => null };
        using var chat = new PompConversationHost(new KnowledgeGuardChecks.Approver(), host, host, NullPompLogger.Instance, () => new CustomToolRegistry(), new SystemOmpProcessLauncher(), options);
        chat.AttachUi(page);
        using (var timeout = new CancellationTokenSource(Patience))
        {
            chat.EnsureStartedAsync(timeout.Token).GetAwaiter().GetResult();
            chat.ActiveSession.WaitForConversationAsync(timeout.Token).GetAwaiter().GetResult();
        }
        JObject Command(JObject args)
        {
            args["requestId"] = Guid.NewGuid().ToString("N");
            var from = page.Mark;
            page.Send(UiMessageTypes.RemoteCommand, args);
            var state = page.WaitFor(from, UiMessageTypes.RemoteState, p => (string?)p["requestId"] == (string?)args["requestId"], (string)args["action"]!);
            Check((bool?)state["ok"] == true, args["action"] + ": " + state["error"]);
            return state;
        }
        var mark = page.Mark;
        var id = (string)Command(new JObject
        {
            ["action"] = "create", ["type"] = "telegram", ["name"] = "Local check", ["access"] = "readOnly",
            ["values"] = new JObject { ["apiBaseUrl"] = bot.Url }, ["secrets"] = new JObject { ["token"] = "123456789:made-up-token" },
        })["createdId"]!;
        page.WaitFor(mark, UiMessageTypes.RemoteState, p => p["connectors"]!.Any(c => (string?)c["id"] == id && (string?)c["state"] == "connected"), "the messenger connection");
        Check(!File.ReadAllText(Directory.EnumerateFiles(host.DataDirectory, "connectors.json", SearchOption.AllDirectories).Single()).Contains("made-up-token"), "the bot token is stored in the clear");

        var heard = bot.Mark;
        bot.Say("Reply with exactly: STRANGER", user: 8);
        Thread.Sleep(4000);
        Check(!bot.Since(heard).Any(t => t.Contains("STRANGER")), "an unpaired account was answered by the model");
        var code = (string)Command(new JObject { ["action"] = "pair", ["id"] = id })["connectors"]!.Single()["pairing"]!["code"]!;
        mark = page.Mark;
        bot.Say("/pair " + code);
        page.WaitFor(mark, UiMessageTypes.RemoteState, p => p["connectors"]!.Any(c => c["users"]!.Any(u => (string?)u["id"] == "7")), "the pairing");
        heard = bot.Mark;
        bot.Say("Do not use tools. Reply with exactly: MESSENGER-OK");
        bot.Heard(heard, t => t.Contains("MESSENGER-OK"), "the model's answer in the messenger");
        Command(new JObject { ["action"] = "setEnabled", ["id"] = id, ["enabled"] = false });
        heard = bot.Mark;
        bot.Say("Reply with exactly: AFTER-OFF");
        Thread.Sleep(4000);
        Check(bot.Since(heard).Length == 0, "a connection that is off still answers");
        Command(new JObject { ["action"] = "delete", ["id"] = id });
        Console.WriteLine("PASS: a messenger connects, ignores an unpaired account, pairs with the code, carries a real answer back, and stays silent once it is off.");
    }
}
