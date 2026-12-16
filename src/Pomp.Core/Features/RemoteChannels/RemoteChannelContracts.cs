using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Pomp.Diagnostics;

namespace Pomp.Features.RemoteChannels
{
    // The messenger-independent contract between the remote channel hub and its adapters (docs/remote-channels.md "정규화 프로토콜").
    // Built-in adapters (Telegram, Discord, Slack, Mattermost, Matrix) and the external adapter runtimes (stdio process, webhook,
    // WebSocket relay) all implement it; the hub never knows which messenger it talks to.

    /// <summary>What a messenger can do. The hub fits every message to it (buttons → numbered text, edits → final message only, …).</summary>
    public sealed class ChannelCapabilities
    {
        /// <summary>Messages can carry buttons whose press arrives as an action (Telegram inline keyboard, Discord components, Slack blocks).</summary>
        public bool Buttons { get; set; }

        /// <summary>A message the adapter sent can be edited later (progress updates).</summary>
        public bool Edit { get; set; }

        /// <summary>Rooms have threads, and inbound messages name the thread they belong to.</summary>
        public bool Threads { get; set; }

        /// <summary>A file can be sent (long answers).</summary>
        public bool Attachments { get; set; }

        /// <summary>The adapter shows approvals and choices itself (<see cref="IRemoteChannelAdapter.AskAsync"/>; external adapters' <c>approval.ask</c>).</summary>
        public bool Approvals { get; set; }

        /// <summary>The longest text one message may carry, in UTF-16 code units.</summary>
        public int MaxMessageLength { get; set; } = 2000;

        /// <summary>How message text is formatted: <see cref="ChannelMarkup"/>.</summary>
        public string Markup { get; set; } = ChannelMarkup.Plain;

        public ChannelCapabilities Clone() => (ChannelCapabilities)MemberwiseClone();
    }

    /// <summary>Text formats: plain text, Markdown (CommonMark subset), Telegram HTML, Slack mrkdwn.</summary>
    public static class ChannelMarkup
    {
        public const string Plain = "plain";
        public const string Markdown = "markdown";
        public const string Html = "html";
        public const string Slack = "slack";
    }

    /// <summary>Kinds of setting field the Remote tab can draw.</summary>
    public static class ChannelFieldType
    {
        public const string Text = "text";
        public const string Secret = "secret";
        public const string Url = "url";
        public const string Number = "number";
        public const string Bool = "bool";
        public const string Select = "select";
        public const string Textarea = "textarea";
        /// <summary>Several lines kept secret as a whole (e.g. KEY=VALUE environment lines of an external adapter).</summary>
        public const string SecretTextarea = "secretTextarea";
    }

    /// <summary>One setting of a messenger type. The Remote tab draws one generic form from these; secret fields are stored with DPAPI.</summary>
    public sealed class ChannelConfigField
    {
        /// <summary>Stable key: letters, digits and '-' / '_', at most 40 characters.</summary>
        public string Key { get; set; } = "";
        public string Label { get; set; } = "";
        public string LabelKo { get; set; } = "";
        /// <summary>One of <see cref="ChannelFieldType"/>.</summary>
        public string Type { get; set; } = ChannelFieldType.Text;
        public bool Required { get; set; }
        /// <summary>The value used when the field is empty (never for a secret).</summary>
        public string? Default { get; set; }
        public string? Placeholder { get; set; }
        /// <summary><see cref="ChannelFieldType.Select"/>: the allowed values.</summary>
        public IReadOnlyList<string>? Options { get; set; }
        /// <summary>Shown under "Advanced" (self-hosted endpoints, test servers).</summary>
        public bool Advanced { get; set; }

        public bool IsSecret => Type == ChannelFieldType.Secret || Type == ChannelFieldType.SecretTextarea;
    }

    /// <summary>A messenger type: a built-in adapter or an external adapter runtime.</summary>
    public sealed class ChannelTypeInfo
    {
        /// <summary>Stable id: telegram, discord, slack, mattermost, matrix, stdio, webhook, websocket.</summary>
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        /// <summary>Korean display name; null keeps <see cref="Name"/> (brand names such as Telegram).</summary>
        public string? NameKo { get; set; }
        /// <summary>Position in the Remote tab's type list (built-in messengers first, external runtimes last).</summary>
        public int Order { get; set; }
        /// <summary>What users type before POMP's commands: "/" or, where the messenger keeps "/" for itself (Slack, Mattermost), "!".</summary>
        public string CommandPrefix { get; set; } = "/";
        public string? Help { get; set; }
        public string? HelpKo { get; set; }
        /// <summary>Capabilities before connecting; an adapter can report the real ones (<see cref="IRemoteChannelSink.SetCapabilities"/>).</summary>
        public ChannelCapabilities Capabilities { get; set; } = new ChannelCapabilities();
        public IReadOnlyList<ChannelConfigField> Fields { get; set; } = Array.Empty<ChannelConfigField>();

        /// <summary>
        /// Where the outside sends to this connector, when it receives on a local address (the webhook): a template whose <c>{id}</c> is the
        /// connector id and <c>{key}</c> a field's value (else its default), e.g. <c>http://127.0.0.1:{listenPort}/pomp/{id}</c>. Null otherwise.
        /// </summary>
        public string? InboundUrl { get; set; }
    }

    /// <summary>A file attached to an inbound message. The hub downloads it into POMP's inbox only when it accepts the message.</summary>
    public sealed class ChannelInboundFile
    {
        public string Name { get; set; } = "";
        public string? MediaType { get; set; }
        public long? Size { get; set; }

        /// <summary>Opens the content; the adapter authenticates the download. Called at most once.</summary>
        public Func<CancellationToken, Task<Stream>> Open { get; set; } = _ => throw new NotSupportedException();
    }

    public static class ChannelInboundKind
    {
        public const string Message = "message";
        /// <summary>A button press. The adapter acknowledges it to the platform itself (Telegram answerCallbackQuery, Discord deferred update, Slack ack).</summary>
        public const string Action = "action";
    }

    /// <summary>Something a messenger user did, in the hub's terms.</summary>
    public sealed class ChannelInbound
    {
        public string Kind { get; set; } = ChannelInboundKind.Message;

        /// <summary>The platform's id of the message; for an action, of the message the button was on.</summary>
        public string MessageId { get; set; } = "";

        /// <summary>The chat, channel or room (the id the adapter sends to).</summary>
        public string RoomId { get; set; } = "";
        public string? RoomName { get; set; }

        /// <summary>The thread inside the room (Telegram topic, Slack thread_ts, Mattermost root_id, Matrix thread), or null.</summary>
        public string? ThreadId { get; set; }

        public string UserId { get; set; } = "";
        public string? UserName { get; set; }

        /// <summary>A one-to-one conversation with the bot.</summary>
        public bool Direct { get; set; }

        /// <summary>
        /// The message is meant for the bot: a direct message, a mention of the bot, a reply to one of its messages, or a slash command.
        /// In shared rooms the hub ignores messages that are not addressed to the bot.
        /// </summary>
        public bool Addressed { get; set; }

        /// <summary>The text with the bot mention removed; null for an action.</summary>
        public string? Text { get; set; }

        /// <summary>action: the id of the pressed button, exactly as the hub set it.</summary>
        public string? ActionId { get; set; }

        /// <summary>When the platform says it was sent (not when POMP received it).</summary>
        public DateTimeOffset At { get; set; }

        public IReadOnlyList<ChannelInboundFile> Files { get; set; } = Array.Empty<ChannelInboundFile>();
    }

    public sealed class ChannelButton
    {
        /// <summary>The action id the press reports: ASCII, at most 60 characters (Telegram's callback data has room for 64 bytes).</summary>
        public string Id { get; set; } = "";
        public string Label { get; set; } = "";
        /// <summary>default, primary or danger.</summary>
        public string Style { get; set; } = "default";
    }

    public sealed class ChannelOutboundFile
    {
        public string Name { get; set; } = "";
        public string MediaType { get; set; } = "text/markdown";
        public byte[] Content { get; set; } = Array.Empty<byte>();
    }

    /// <summary>One message to send, or the new content of one to edit; the hub already fitted it to the adapter's capabilities.</summary>
    public sealed class ChannelOutbound
    {
        public string RoomId { get; set; } = "";
        public string? ThreadId { get; set; }
        /// <summary>Text in <see cref="Markup"/>, at most <see cref="ChannelCapabilities.MaxMessageLength"/> long.</summary>
        public string Text { get; set; } = "";
        public string Markup { get; set; } = ChannelMarkup.Plain;
        /// <summary>Only when the adapter declared <see cref="ChannelCapabilities.Buttons"/>; an edit with none removes the buttons.</summary>
        public IReadOnlyList<ChannelButton> Buttons { get; set; } = Array.Empty<ChannelButton>();
        /// <summary>The platform message id this one answers, or null.</summary>
        public string? ReplyTo { get; set; }
        /// <summary>Only when the adapter declared <see cref="ChannelCapabilities.Attachments"/>.</summary>
        public ChannelOutboundFile? File { get; set; }
    }

    /// <summary>An approval or choice the adapter shows natively (<see cref="ChannelCapabilities.Approvals"/>); answers come back as actions with the option ids.</summary>
    public sealed class ChannelPrompt
    {
        public string RoomId { get; set; } = "";
        public string? ThreadId { get; set; }
        public string PromptId { get; set; } = "";
        public string Title { get; set; } = "";
        public string? Detail { get; set; }
        public IReadOnlyList<ChannelButton> Options { get; set; } = Array.Empty<ChannelButton>();
    }

    public enum ChannelState
    {
        Stopped,
        Connecting,
        Connected,
        Reconnecting,
        Error,
    }

    /// <summary>Where an adapter reports. Thread-safe; every call returns quickly (the hub queues the work).</summary>
    public interface IRemoteChannelSink
    {
        void Receive(ChannelInbound inbound);

        /// <summary>The connection state; <paramref name="detail"/> is shown in the Remote tab and must never contain a secret.</summary>
        void SetState(ChannelState state, string? detail = null);

        /// <summary>Who the bot is on the platform (e.g. "@pomp_bot"), shown in the Remote tab.</summary>
        void SetIdentity(string? identity);

        /// <summary>Capabilities learned after connecting (an external adapter's hello).</summary>
        void SetCapabilities(ChannelCapabilities capabilities);
    }

    /// <summary>
    /// One connection to one messenger account. Created for each start and disposed after the stop. Implementations are thread-safe:
    /// the hub may send while the adapter receives.
    /// </summary>
    public interface IRemoteChannelAdapter : IDisposable
    {
        /// <summary>
        /// Connects and starts receiving in the background. Returns once connected; throws (with a user-facing message that never
        /// contains a secret) when the settings are wrong, e.g. a rejected token. Network failures after that are retried by the
        /// adapter itself with backoff, reporting <see cref="ChannelState.Reconnecting"/>.
        /// </summary>
        Task StartAsync(IRemoteChannelSink sink, CancellationToken cancellationToken);

        /// <summary>Sends one message; returns the platform's message id (for later edits) or null.</summary>
        Task<string?> SendAsync(ChannelOutbound message, CancellationToken cancellationToken);

        /// <summary>Replaces the text and buttons of a message this adapter sent. Only called when <see cref="ChannelCapabilities.Edit"/>.</summary>
        Task EditAsync(string messageId, ChannelOutbound message, CancellationToken cancellationToken);

        /// <summary>Shows an approval or choice natively; returns its message id or null. Only called when <see cref="ChannelCapabilities.Approvals"/>.</summary>
        Task<string?> AskAsync(ChannelPrompt prompt, CancellationToken cancellationToken);

        /// <summary>Stops receiving and closes the connections; idempotent.</summary>
        Task StopAsync();
    }

    /// <summary>
    /// An adapter that can check its settings without receiving anything (the Remote tab's test): it validates the credentials and the
    /// addresses it would use and consumes no message (no long poll, no gateway session). The hub creates the adapter, calls this instead
    /// of <see cref="IRemoteChannelAdapter.StartAsync"/>, then disposes it. Returns a short description of what it reached (the bot's name)
    /// or throws with a user-facing reason that never contains a secret.
    /// </summary>
    public interface IRemoteChannelTester
    {
        Task<string?> TestAsync(CancellationToken cancellationToken);
    }

    /// <summary>
    /// Thrown by <see cref="IRemoteChannelAdapter.StartAsync"/> when retrying cannot help until the settings change: a rejected token,
    /// a privileged intent the platform refuses, a close code the platform says never to reconnect after. The hub shows the message
    /// (user-facing, never a secret) and does not retry until the connector's settings change or it is switched off and on.
    /// </summary>
    public sealed class RemoteChannelFatalException : Exception
    {
        public RemoteChannelFatalException(string message)
            : base(message)
        {
        }

        public RemoteChannelFatalException(string message, Exception innerException)
            : base(message, innerException)
        {
        }
    }

    /// <summary>What an adapter gets: its settings (secrets decrypted), a folder for its own state, a logger.</summary>
    public sealed class RemoteChannelContext
    {
        public string ConnectorId { get; set; } = "";

        /// <summary>The connection's display name (e.g. "업무 Telegram"); never a secret.</summary>
        public string ConnectorName { get; set; } = "";

        /// <summary>Every field of the type by key: the saved value, else the field's default; secrets decrypted.</summary>
        public IReadOnlyDictionary<string, string> Values { get; set; } = new Dictionary<string, string>(StringComparer.Ordinal);

        /// <summary>A folder only this connector uses (Telegram's update offset, Matrix's sync token, …), created by the hub.</summary>
        public string StateDirectory { get; set; } = "";

        public IPompLogger Logger { get; set; } = NullPompLogger.Instance;

        public string Value(string key, string fallback = "") =>
            Values.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) ? value.Trim() : fallback;

        public bool Flag(string key, bool fallback = false) =>
            Values.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) ? string.Equals(value.Trim(), "true", StringComparison.OrdinalIgnoreCase) : fallback;

        public int Number(string key, int fallback) =>
            Values.TryGetValue(key, out var value) && int.TryParse(value?.Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var number) ? number : fallback;
    }

    /// <summary>A messenger type. Implementations in <c>Pomp.Features.RemoteChannels.Adapters</c> are found by <see cref="RemoteChannelRegistry"/>.</summary>
    public interface IRemoteChannelFactory
    {
        ChannelTypeInfo Info { get; }

        IRemoteChannelAdapter Create(RemoteChannelContext context);
    }

    /// <summary>
    /// The messenger types: every public <see cref="IRemoteChannelFactory"/> with a parameterless constructor in the namespace
    /// <c>Pomp.Features.RemoteChannels.Adapters</c> of this assembly, plus any given (tests).
    /// </summary>
    public sealed class RemoteChannelRegistry
    {
        public const string AdapterNamespace = "Pomp.Features.RemoteChannels.Adapters";

        private readonly Dictionary<string, IRemoteChannelFactory> _byId = new Dictionary<string, IRemoteChannelFactory>(StringComparer.Ordinal);

        public RemoteChannelRegistry(IEnumerable<IRemoteChannelFactory>? additional = null, bool includeBuiltIn = true)
        {
            var factories = new List<IRemoteChannelFactory>();
            if (includeBuiltIn) factories.AddRange(Discover(typeof(RemoteChannelRegistry).Assembly));
            if (additional != null) factories.AddRange(additional);
            foreach (var factory in factories)
            {
                var id = factory.Info.Id;
                if (string.IsNullOrEmpty(id) || id.Length > 40 || !id.All(c => (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '-'))
                    throw new InvalidOperationException("Invalid messenger type id: " + id);
                if (_byId.ContainsKey(id)) throw new InvalidOperationException("Duplicate messenger type: " + id);
                _byId.Add(id, factory);
            }
            Types = _byId.Values.Select(factory => factory.Info).OrderBy(info => info.Order).ThenBy(info => info.Id, StringComparer.Ordinal).ToList();
        }

        public IReadOnlyList<ChannelTypeInfo> Types { get; }

        public IRemoteChannelFactory? Find(string id) => _byId.TryGetValue(id, out var factory) ? factory : null;

        private static IEnumerable<IRemoteChannelFactory> Discover(Assembly assembly)
        {
            Type[] types;
            try { types = assembly.GetTypes(); }
            catch (ReflectionTypeLoadException ex) { types = ex.Types.Where(type => type != null).ToArray()!; }
            return types
                .Where(type => type.IsClass && !type.IsAbstract && type.IsPublic && type.Namespace == AdapterNamespace
                    && typeof(IRemoteChannelFactory).IsAssignableFrom(type) && type.GetConstructor(Type.EmptyTypes) != null)
                .Select(type => (IRemoteChannelFactory)Activator.CreateInstance(type)!)
                .ToList();
        }
    }

    /// <summary>Reconnect delays: 1 s doubling to 60 s, with ±20 % jitter. Not thread-safe; one per connection loop.</summary>
    public sealed class ChannelBackoff
    {
        private readonly double _minMs;
        private readonly double _maxMs;
        private readonly Random _random = new Random();
        private int _attempt;

        public ChannelBackoff(TimeSpan? min = null, TimeSpan? max = null)
        {
            _minMs = (min ?? TimeSpan.FromSeconds(1)).TotalMilliseconds;
            _maxMs = (max ?? TimeSpan.FromSeconds(60)).TotalMilliseconds;
        }

        public TimeSpan Next()
        {
            var delay = Math.Min(_maxMs, _minMs * Math.Pow(2, Math.Min(_attempt, 30)));
            _attempt++;
            return TimeSpan.FromMilliseconds(delay * (0.8 + _random.NextDouble() * 0.4));
        }

        public void Reset() => _attempt = 0;
    }

    /// <summary>HTTP clients for messenger APIs: the system proxy (company networks), no automatic redirects (an authenticated call never follows one).</summary>
    public static class ChannelHttp
    {
        public static HttpClient Create(TimeSpan timeout) =>
            new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) { Timeout = timeout };
    }
}
