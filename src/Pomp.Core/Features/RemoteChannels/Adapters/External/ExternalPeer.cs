using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Pomp.Diagnostics;
using Pomp.Hosting;
using Pomp.Json;

namespace Pomp.Features.RemoteChannels.Adapters.External
{
    /// <summary>
    /// External adapter protocol v1 (docs/remote-channels.md §8) shared by the stdio, WebSocket and webhook runtimes: parsing,
    /// adapter → POMP mapping onto the sink, POMP → adapter message building, and redaction of the connector's secrets from
    /// everything the adapter says that reaches a log or the Remote tab.
    /// </summary>
    internal sealed class ExternalPeer
    {
        public const int ProtocolVersion = 1;

        /// <summary>The largest message either side may send, in UTF-8 bytes.</summary>
        public const int MaxMessageBytes = 1024 * 1024;

        public const int DefaultMaxMessageLength = 4000;

        public static readonly TimeSpan HelloTimeout = TimeSpan.FromSeconds(15);

        public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);

        /// <summary>The connector setting that lets attachment URLs reach private networks.</summary>
        public const string PrivateFileHostsKey = "privateFileHosts";

        private const int MaxFiles = 20;
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false);

        private readonly string[] _secrets;
        private readonly string _prefix;

        /// <param name="secrets">Values that must never reach a log or the Remote tab (tokens, keys, env values).</param>
        /// <param name="localPaths">Attachments may name local files (only a local process the user configured: stdio).</param>
        public ExternalPeer(RemoteChannelContext context, IEnumerable<string> secrets, bool localPaths)
        {
            LocalPaths = localPaths;
            var privateHosts = context.Flag(PrivateFileHostsKey);
            AddressAllowed = address => ExternalFiles.IsAllowed(address, privateHosts);
            ConnectorId = context.ConnectorId;
            ConnectorName = string.IsNullOrWhiteSpace(context.ConnectorName) ? context.ConnectorId : context.ConnectorName;
            Logger = context.Logger;
            _secrets = secrets.Where(secret => !string.IsNullOrEmpty(secret) && secret.Length >= 4).Distinct(StringComparer.Ordinal)
                .OrderByDescending(secret => secret.Length).ToArray();
            _prefix = "Remote adapter " + ConnectorId + ": ";
        }

        public string ConnectorId { get; }

        public string ConnectorName { get; }

        public IPompLogger Logger { get; }

        public bool LocalPaths { get; }

        /// <summary>Which resolved addresses an attachment URL may reach (replaceable by tests, whose servers are all on loopback).</summary>
        internal Func<System.Net.IPAddress, bool> AddressAllowed { get; set; }

        /// <summary>The "Private network files" field shared by the external types.</summary>
        public static ChannelConfigField PrivateFileHostsField() => new ChannelConfigField
        {
            Key = PrivateFileHostsKey,
            Label = "Private network files",
            LabelKo = "사내망 파일 허용",
            Type = ChannelFieldType.Bool,
            Advanced = true,
        };

        /// <summary>Capabilities before an adapter reports its own.</summary>
        public static ChannelCapabilities DefaultCapabilities() =>
            new ChannelCapabilities { MaxMessageLength = DefaultMaxMessageLength, Markup = ChannelMarkup.Plain };

        public void Log(PompLogLevel level, string message) => Logger.Log(level, _prefix + message);

        /// <summary>One line of adapter text safe to show: secrets replaced by ***, control characters flattened, at most <paramref name="max"/> characters.</summary>
        public string Clean(string? text, int max)
        {
            if (string.IsNullOrEmpty(text)) return "";
            var value = text!;
            foreach (var secret in _secrets)
            {
                if (value.IndexOf(secret, StringComparison.Ordinal) >= 0) value = value.Replace(secret, "***");
            }
            var builder = new StringBuilder(Math.Min(value.Length, max + 1));
            foreach (var c in value)
            {
                if (builder.Length >= max)
                {
                    builder.Append('…');
                    break;
                }
                builder.Append(char.IsControl(c) ? ' ' : c);
            }
            return builder.ToString().Trim();
        }

        /// <summary>One adapter message, or null (logged) when it is not a JSON object with a type.</summary>
        public JObject? Parse(string text)
        {
            JObject message;
            try
            {
                message = PompJson.ParseObject(text);
            }
            catch (JsonException)
            {
                Log(PompLogLevel.Warning, "ignored a message that is not a JSON object.");
                return null;
            }
            if (string.IsNullOrEmpty(Str(message, "type")))
            {
                Log(PompLogLevel.Warning, "ignored a message without a type.");
                return null;
            }
            return message;
        }

        /// <summary>The message as UTF-8 JSON; throws when it is larger than the protocol allows.</summary>
        public static byte[] Encode(JObject message)
        {
            var bytes = Utf8.GetBytes(message.ToString(Formatting.None));
            if (bytes.Length > MaxMessageBytes)
                throw new InvalidOperationException(PompLanguage.Pick("외부 어댑터로 보낼 메시지가 1 MB를 넘어요.", "The message for the external adapter is larger than 1 MB."));
            return bytes;
        }

        public static string Serialize(JObject message) => Utf8.GetString(Encode(message));

        /// <summary>
        /// Applies message.in, action.in, state, identity and log to the sink. False for every other type (hello and result belong
        /// to the transport; unknown types are for newer protocol versions).
        /// </summary>
        public bool Dispatch(JObject message, IRemoteChannelSink sink)
        {
            switch (Str(message, "type"))
            {
                case "message.in":
                    var inbound = ReadMessage(message);
                    if (inbound != null) sink.Receive(inbound);
                    return true;
                case "action.in":
                    var action = ReadAction(message);
                    if (action != null) sink.Receive(action);
                    return true;
                case "state":
                    var state = ReadState(Str(message, "state"));
                    if (state == null)
                    {
                        Log(PompLogLevel.Warning, "ignored an unknown state.");
                        return true;
                    }
                    var detail = Clean(Str(message, "detail"), 300);
                    sink.SetState(state.Value, detail.Length == 0 ? null : detail);
                    return true;
                case "identity":
                    var identity = Clean(Str(message, "identity"), 100);
                    sink.SetIdentity(identity.Length == 0 ? null : identity);
                    return true;
                case "log":
                    Log(ReadLevel(Str(message, "level")), Clean(Str(message, "message"), 1000));
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>hello's capabilities: unknown or missing flags are off, the length defaults to 4000 and the markup to plain.</summary>
        public static ChannelCapabilities ReadCapabilities(JToken? token)
        {
            var capabilities = token as JObject;
            var length = Int(capabilities, "maxMessageLength");
            var markup = Str(capabilities, "markup");
            return new ChannelCapabilities
            {
                Buttons = Bool(capabilities, "buttons") ?? false,
                Edit = Bool(capabilities, "edit") ?? false,
                Threads = Bool(capabilities, "threads") ?? false,
                Attachments = Bool(capabilities, "attachments") ?? false,
                Approvals = Bool(capabilities, "approvals") ?? false,
                MaxMessageLength = length > 0 ? (int)Math.Min(Math.Max(length.Value, 100), 100_000) : DefaultMaxMessageLength,
                Markup = IsMarkup(markup) ? markup! : ChannelMarkup.Plain,
            };
        }

        public static bool IsMarkup(string? markup) =>
            markup == ChannelMarkup.Plain || markup == ChannelMarkup.Markdown || markup == ChannelMarkup.Html || markup == ChannelMarkup.Slack;

        /// <param name="test">The Remote tab's connection test: the adapter should answer hello but deliver no messages.</param>
        public JObject Init(bool test = false)
        {
            var init = new JObject
            {
                ["type"] = "init",
                ["protocol"] = ProtocolVersion,
                ["connector"] = new JObject { ["id"] = ConnectorId, ["name"] = ConnectorName },
            };
            if (test) init["test"] = true;
            return init;
        }

        /// <summary>A reachability check for the webhook's outbound URL (no <c>re</c>; any 2xx answers it).</summary>
        public static JObject Ping() => new JObject { ["type"] = "ping" };

        public static JObject Shutdown() => new JObject { ["type"] = "shutdown" };

        public static JObject Send(string re, ChannelOutbound message, ChannelCapabilities capabilities)
        {
            var json = new JObject { ["type"] = "message.send", ["re"] = re, ["room"] = message.RoomId };
            if (message.ThreadId != null) json["thread"] = message.ThreadId;
            json["text"] = message.Text;
            json["markup"] = message.Markup;
            if (capabilities.Buttons && message.Buttons.Count > 0) json["buttons"] = Buttons(message.Buttons);
            if (!string.IsNullOrEmpty(message.ReplyTo)) json["replyTo"] = message.ReplyTo;
            if (capabilities.Attachments && message.File != null)
            {
                json["file"] = new JObject
                {
                    ["name"] = message.File.Name,
                    ["mediaType"] = message.File.MediaType,
                    ["base64"] = Convert.ToBase64String(message.File.Content),
                };
            }
            return json;
        }

        public static JObject Edit(string re, string messageId, ChannelOutbound message, ChannelCapabilities capabilities)
        {
            var json = new JObject { ["type"] = "message.edit", ["re"] = re, ["messageId"] = messageId, ["room"] = message.RoomId };
            if (message.ThreadId != null) json["thread"] = message.ThreadId;
            json["text"] = message.Text;
            json["markup"] = message.Markup;
            // An edit without buttons removes them, so the list is always there when the adapter has buttons.
            if (capabilities.Buttons) json["buttons"] = Buttons(message.Buttons);
            return json;
        }

        public static JObject Ask(string re, ChannelPrompt prompt)
        {
            var json = new JObject { ["type"] = "approval.ask", ["re"] = re, ["promptId"] = prompt.PromptId, ["room"] = prompt.RoomId };
            if (prompt.ThreadId != null) json["thread"] = prompt.ThreadId;
            json["title"] = prompt.Title;
            if (!string.IsNullOrEmpty(prompt.Detail)) json["detail"] = prompt.Detail;
            json["options"] = Buttons(prompt.Options);
            return json;
        }

        /// <summary>The adapter's refusal in a result (or a webhook answer) as an exception, its text cleaned.</summary>
        public Exception Refusal(JObject result) =>
            new InvalidOperationException(PompLanguage.Pick("외부 어댑터가 요청을 처리하지 못했어요: ", "The external adapter refused the request: ")
                + Clean(Str(result, "error") ?? "-", 300));

        /// <summary>A string or integer property as text; null for anything else.</summary>
        public static string? Str(JObject? json, string key)
        {
            if (json == null || !(json[key] is JValue value)) return null;
            switch (value.Type)
            {
                case JTokenType.String:
                    return (string?)value.Value;
                case JTokenType.Integer:
                    return Convert.ToString(value.Value, CultureInfo.InvariantCulture);
                default:
                    return null;
            }
        }

        public static bool? Bool(JObject? json, string key)
        {
            if (json == null || !(json[key] is JValue value)) return null;
            if (value.Type == JTokenType.Boolean) return (bool)value.Value!;
            if (value.Type == JTokenType.String && bool.TryParse((string?)value.Value, out var parsed)) return parsed;
            return null;
        }

        public static long? Int(JObject? json, string key)
        {
            if (json == null || !(json[key] is JValue value)) return null;
            if (value.Type == JTokenType.Integer) return Convert.ToInt64(value.Value, CultureInfo.InvariantCulture);
            if (value.Type == JTokenType.Float) return (long)Convert.ToDouble(value.Value, CultureInfo.InvariantCulture);
            if (value.Type == JTokenType.String && long.TryParse((string?)value.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)) return parsed;
            return null;
        }

        /// <summary>An ISO 8601 string or Unix milliseconds (number or digits); now when missing or unreadable.</summary>
        public static DateTimeOffset ReadTime(JToken? token)
        {
            if (token is JValue value)
            {
                try
                {
                    switch (value.Type)
                    {
                        case JTokenType.Integer:
                        case JTokenType.Float:
                            return DateTimeOffset.FromUnixTimeMilliseconds((long)Convert.ToDouble(value.Value, CultureInfo.InvariantCulture));
                        case JTokenType.String:
                            var text = ((string?)value.Value ?? "").Trim();
                            if (long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var ms)) return DateTimeOffset.FromUnixTimeMilliseconds(ms);
                            if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)) return at;
                            break;
                    }
                }
                catch (ArgumentOutOfRangeException)
                {
                    // Out of range: treat as missing.
                }
            }
            return DateTimeOffset.UtcNow;
        }

        private ChannelInbound? ReadMessage(JObject message)
        {
            var room = Str(message, "room");
            var user = Str(message, "user");
            if (string.IsNullOrEmpty(room) || string.IsNullOrEmpty(user))
            {
                Log(PompLogLevel.Warning, "ignored message.in without room or user.");
                return null;
            }
            var text = Str(message, "text") ?? "";
            var direct = Bool(message, "direct") ?? false;
            return new ChannelInbound
            {
                Kind = ChannelInboundKind.Message,
                MessageId = Str(message, "id") ?? "",
                RoomId = room!,
                RoomName = Str(message, "roomName"),
                ThreadId = NullIfEmpty(Str(message, "thread")),
                UserId = user!,
                UserName = Str(message, "userName"),
                Direct = direct,
                Addressed = Bool(message, "addressed") ?? (direct || text.StartsWith("/", StringComparison.Ordinal) || text.StartsWith("!", StringComparison.Ordinal)),
                Text = text,
                At = ReadTime(message["at"]),
                Files = ReadFiles(message["files"]),
            };
        }

        private ChannelInbound? ReadAction(JObject message)
        {
            var room = Str(message, "room");
            var user = Str(message, "user");
            var action = Str(message, "action");
            if (string.IsNullOrEmpty(room) || string.IsNullOrEmpty(user) || string.IsNullOrEmpty(action))
            {
                Log(PompLogLevel.Warning, "ignored action.in without room, user or action.");
                return null;
            }
            return new ChannelInbound
            {
                Kind = ChannelInboundKind.Action,
                MessageId = Str(message, "messageId") ?? "",
                RoomId = room!,
                RoomName = Str(message, "roomName"),
                ThreadId = NullIfEmpty(Str(message, "thread")),
                UserId = user!,
                UserName = Str(message, "userName"),
                Direct = Bool(message, "direct") ?? false,
                // A button press always answers one of the bot's own messages.
                Addressed = true,
                ActionId = action,
                At = ReadTime(message["at"]),
            };
        }

        private IReadOnlyList<ChannelInboundFile> ReadFiles(JToken? token)
        {
            if (!(token is JArray array) || array.Count == 0) return Array.Empty<ChannelInboundFile>();
            var files = new List<ChannelInboundFile>();
            foreach (var item in array.OfType<JObject>().Take(MaxFiles))
            {
                var name = Str(item, "name");
                var file = new ChannelInboundFile
                {
                    Name = string.IsNullOrWhiteSpace(name) ? "file" : name!,
                    MediaType = Str(item, "mediaType"),
                    Size = Int(item, "size"),
                };
                var url = Str(item, "url");
                var path = Str(item, "path");
                var base64 = Str(item, "base64");
                if (!string.IsNullOrEmpty(url))
                {
                    if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                    {
                        Log(PompLogLevel.Warning, "ignored a file whose url is not http(s).");
                        continue;
                    }
                    var allowed = AddressAllowed;
                    file.Open = cancellationToken => ExternalFiles.DownloadAsync(uri, allowed, cancellationToken);
                }
                else if (!string.IsNullOrEmpty(path))
                {
                    if (!LocalPaths)
                    {
                        Log(PompLogLevel.Warning, "ignored a file with a local path: only a stdio adapter may name local files.");
                        continue;
                    }
                    var full = ExternalFiles.LocalPath(path!);
                    if (full == null)
                    {
                        Log(PompLogLevel.Warning, "ignored a file whose path is not a full path on a local drive.");
                        continue;
                    }
                    file.Open = _ => Task.FromResult(ExternalFiles.OpenLocal(full));
                }
                else if (!string.IsNullOrEmpty(base64))
                {
                    var data = base64!;
                    file.Size ??= data.Length / 4 * 3 - (data.EndsWith("==", StringComparison.Ordinal) ? 2 : data.EndsWith("=", StringComparison.Ordinal) ? 1 : 0);
                    file.Open = _ =>
                    {
                        try
                        {
                            return Task.FromResult<Stream>(new MemoryStream(Convert.FromBase64String(data), writable: false));
                        }
                        catch (FormatException)
                        {
                            throw new InvalidDataException(PompLanguage.Pick("첨부의 base64가 올바르지 않아요.", "The attachment's base64 is not valid."));
                        }
                    };
                }
                else
                {
                    Log(PompLogLevel.Warning, "ignored a file without url, path or base64.");
                    continue;
                }
                files.Add(file);
            }
            return files;
        }

        private static ChannelState? ReadState(string? state)
        {
            switch (state)
            {
                case "connecting": return ChannelState.Connecting;
                case "connected": return ChannelState.Connected;
                case "reconnecting": return ChannelState.Reconnecting;
                case "error": return ChannelState.Error;
                default: return null;
            }
        }

        private static PompLogLevel ReadLevel(string? level)
        {
            switch (level)
            {
                case "error": return PompLogLevel.Error;
                case "warn":
                case "warning": return PompLogLevel.Warning;
                case "info": return PompLogLevel.Info;
                default: return PompLogLevel.Debug;
            }
        }

        private static JArray Buttons(IReadOnlyList<ChannelButton> buttons) =>
            new JArray(buttons.Select(button => new JObject { ["id"] = button.Id, ["label"] = button.Label, ["style"] = button.Style }));

        private static string? NullIfEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;
    }
}
