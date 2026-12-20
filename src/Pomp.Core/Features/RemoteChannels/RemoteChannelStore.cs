using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Pomp.Diagnostics;
using Pomp.Internal;

namespace Pomp.Features.RemoteChannels
{
    // connectors.json (docs/remote-channels.md "저장 위치"): the user's connectors, shared by every VS window. Secrets are DPAPI blobs.

    internal static class RemoteSessionPolicy
    {
        public const string Room = "room";
        public const string Thread = "thread";
        public const string Shared = "shared";

        public static bool IsValid(string? value) => value == Room || value == Thread || value == Shared;
    }

    internal sealed class RemoteConnectorUser
    {
        public string Id { get; set; } = "";
        public string? Name { get; set; }
        public DateTimeOffset? PairedAt { get; set; }
    }

    internal sealed class RemoteConnectorRoom
    {
        public string Id { get; set; } = "";
        public string? Name { get; set; }
        public DateTimeOffset? AddedAt { get; set; }
    }

    internal sealed class RemoteRoute
    {
        public string Id { get; set; } = "";
        public string Room { get; set; } = "";
        public string? Thread { get; set; }
        public string? Label { get; set; }
        public RemoteTarget Target { get; set; } = new RemoteTarget();
        /// <summary>One of <see cref="RemoteAccess"/>, or null for the connector's access.</summary>
        public string? Access { get; set; }
    }

    internal sealed class RemoteLimits
    {
        public const long DefaultTokensPerMessage = 200000;
        public const long DefaultTokensPerDay = 2000000;
        public const long DefaultMessagesPerHour = 30;
        public const long DefaultStaleMinutes = 10;

        /// <summary>The longest staleMinutes (a day): beyond it, messages from a long-closed VS would still run.</summary>
        public const long MaxStaleMinutes = 1440;

        /// <summary>0 (no stale check) up to <see cref="MaxStaleMinutes"/>.</summary>
        public static long ClampStale(long minutes) => minutes < 0 ? DefaultStaleMinutes : Math.Min(minutes, MaxStaleMinutes);

        /// <summary>0 = unlimited (every limit).</summary>
        public long TokensPerMessage { get; set; } = DefaultTokensPerMessage;
        public long TokensPerDay { get; set; } = DefaultTokensPerDay;
        public long MessagesPerHour { get; set; } = DefaultMessagesPerHour;
        public long StaleMinutes { get; set; } = DefaultStaleMinutes;
    }

    /// <summary>A pairing in progress: only the code's hash is stored, so any window can check it while only the asking window shows it.</summary>
    internal sealed class RemotePairing
    {
        public string Hash { get; set; } = "";
        public DateTimeOffset ExpiresAt { get; set; }
        public int Tries { get; set; }
    }

    internal sealed class RemoteConnector
    {
        public string Id { get; set; } = "";
        public string Type { get; set; } = "";
        public string Name { get; set; } = "";
        public bool Enabled { get; set; } = true;
        public DateTimeOffset? CreatedAt { get; set; }
        /// <summary>Non-secret values by field key.</summary>
        public Dictionary<string, string> Values { get; set; } = new Dictionary<string, string>(StringComparer.Ordinal);
        /// <summary>Secret values by field key: base64 DPAPI blobs.</summary>
        public Dictionary<string, string> Secrets { get; set; } = new Dictionary<string, string>(StringComparer.Ordinal);
        public string? Workspace { get; set; }
        public string Access { get; set; } = RemoteAccess.Ask;
        public string SessionPolicy { get; set; } = RemoteSessionPolicy.Room;
        public RemoteTarget DefaultTarget { get; set; } = new RemoteTarget();
        public List<RemoteRoute> Routes { get; set; } = new List<RemoteRoute>();
        public bool AllowDirect { get; set; } = true;
        public bool AllowRooms { get; set; } = true;
        public List<RemoteConnectorUser> Users { get; set; } = new List<RemoteConnectorUser>();
        public List<RemoteConnectorRoom> Rooms { get; set; } = new List<RemoteConnectorRoom>();
        public RemoteLimits Limits { get; set; } = new RemoteLimits();
        public RemotePairing? Pairing { get; set; }

        /// <summary>What the running adapter depends on: a change restarts it.</summary>
        public string Fingerprint()
        {
            var text = new StringBuilder(Type).Append('\n').Append(Name);
            foreach (var pair in Values.OrderBy(p => p.Key, StringComparer.Ordinal)) text.Append('\n').Append(pair.Key).Append('=').Append(pair.Value);
            foreach (var pair in Secrets.OrderBy(p => p.Key, StringComparer.Ordinal)) text.Append("\n!").Append(pair.Key).Append('=').Append(pair.Value);
            return RemoteJson.Sha256(text.ToString());
        }

        public RemoteConnector Clone() => FromJson(ToJson())!;

        public JObject ToJson() => new JObject
        {
            ["id"] = Id,
            ["type"] = Type,
            ["name"] = Name,
            ["enabled"] = Enabled,
            ["createdAt"] = RemoteJson.Date(CreatedAt),
            ["values"] = new JObject(Values.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => new JProperty(p.Key, p.Value))),
            ["secrets"] = new JObject(Secrets.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => new JProperty(p.Key, p.Value))),
            ["workspace"] = Workspace,
            ["access"] = Access,
            ["sessionPolicy"] = SessionPolicy,
            ["defaultTarget"] = RemoteJson.Target(DefaultTarget),
            ["routes"] = new JArray(Routes.Select(r => new JObject
            {
                ["id"] = r.Id,
                ["room"] = r.Room,
                ["thread"] = r.Thread,
                ["label"] = r.Label,
                ["target"] = RemoteJson.Target(r.Target),
                ["access"] = r.Access,
            })),
            ["allowDirect"] = AllowDirect,
            ["allowRooms"] = AllowRooms,
            ["users"] = new JArray(Users.Select(u => new JObject { ["id"] = u.Id, ["name"] = u.Name, ["pairedAt"] = RemoteJson.Date(u.PairedAt) })),
            ["rooms"] = new JArray(Rooms.Select(r => new JObject { ["id"] = r.Id, ["name"] = r.Name, ["addedAt"] = RemoteJson.Date(r.AddedAt) })),
            ["limits"] = new JObject
            {
                ["tokensPerMessage"] = Limits.TokensPerMessage,
                ["tokensPerDay"] = Limits.TokensPerDay,
                ["messagesPerHour"] = Limits.MessagesPerHour,
                ["staleMinutes"] = Limits.StaleMinutes,
            },
            ["pairing"] = Pairing == null ? null : new JObject
            {
                ["hash"] = Pairing.Hash,
                ["expiresAt"] = RemoteJson.Date(Pairing.ExpiresAt),
                ["tries"] = Pairing.Tries,
            },
        };

        public static RemoteConnector? FromJson(JObject? json)
        {
            if (json == null || json["id"] is not JValue { Value: string id } || string.IsNullOrEmpty(id)
                || json["type"] is not JValue { Value: string type } || string.IsNullOrEmpty(type)
                || json["enabled"]?.Type is not (null or JTokenType.Boolean)
                || json["allowDirect"]?.Type is not (null or JTokenType.Boolean) || json["allowRooms"]?.Type is not (null or JTokenType.Boolean)
                || json["values"]?.Type is not (null or JTokenType.Object) || json["secrets"]?.Type is not (null or JTokenType.Object)
                || json["routes"]?.Type is not (null or JTokenType.Array) || json["users"]?.Type is not (null or JTokenType.Array)
                || json["rooms"]?.Type is not (null or JTokenType.Array) || json["limits"]?.Type is not (null or JTokenType.Object)
                || json["pairing"]?.Type is not (null or JTokenType.Null or JTokenType.Object)
                || json["defaultTarget"] != null && RemoteJson.ParseTarget(json["defaultTarget"] as JObject) == null) return null;
            var connector = new RemoteConnector
            {
                Id = id!,
                Type = type!,
                Name = RemoteJson.Str(json, "name") ?? id!,
                Enabled = RemoteJson.Bool(json, "enabled", true),
                CreatedAt = RemoteJson.ParseDate(RemoteJson.Str(json, "createdAt")),
                Workspace = RemoteJson.Str(json, "workspace"),
                Access = RemoteJson.Str(json, "access") ?? RemoteAccess.Ask,
                SessionPolicy = RemoteJson.Str(json, "sessionPolicy") ?? RemoteSessionPolicy.Room,
                DefaultTarget = RemoteJson.ParseTarget(json["defaultTarget"] as JObject) ?? new RemoteTarget(),
                AllowDirect = RemoteJson.Bool(json, "allowDirect", true),
                AllowRooms = RemoteJson.Bool(json, "allowRooms", true),
            };
            if (json["values"] is JObject values)
                foreach (var property in values.Properties())
                    if (property.Value.Type == JTokenType.String) connector.Values[property.Name] = (string)property.Value!;
                    else return null;
            if (json["secrets"] is JObject secrets)
                foreach (var property in secrets.Properties())
                    if (property.Value.Type == JTokenType.String) connector.Secrets[property.Name] = (string)property.Value!;
                    else return null;
            if (json["routes"] is JArray routes)
                foreach (var item in routes)
                {
                    if (item is not JObject route || route["room"] is not JValue { Value: string room } || string.IsNullOrEmpty(room)
                        || RemoteJson.ParseTarget(route["target"] as JObject) is not RemoteTarget target) return null;
                    connector.Routes.Add(new RemoteRoute
                    {
                        Id = RemoteJson.Str(route, "id") ?? RemoteJson.NewId("r-", 6),
                        Room = room!,
                        Thread = RemoteJson.Str(route, "thread"),
                        Label = RemoteJson.Str(route, "label"),
                        Target = target,
                        Access = RemoteJson.Str(route, "access"),
                    });
                }
            if (json["users"] is JArray users)
                foreach (var item in users)
                {
                    if (item is not JObject user || user["id"] is not JValue { Value: string userId } || string.IsNullOrEmpty(userId)) return null;
                    connector.Users.Add(new RemoteConnectorUser { Id = userId, Name = RemoteJson.Str(user, "name"), PairedAt = RemoteJson.ParseDate(RemoteJson.Str(user, "pairedAt")) });
                }
            if (json["rooms"] is JArray rooms)
                foreach (var item in rooms)
                {
                    if (item is not JObject room || room["id"] is not JValue { Value: string roomId } || string.IsNullOrEmpty(roomId)) return null;
                    connector.Rooms.Add(new RemoteConnectorRoom { Id = roomId, Name = RemoteJson.Str(room, "name"), AddedAt = RemoteJson.ParseDate(RemoteJson.Str(room, "addedAt")) });
                }
            if (json["limits"] is JObject limits)
            {
                connector.Limits.TokensPerMessage = RemoteJson.Long(limits, "tokensPerMessage", RemoteLimits.DefaultTokensPerMessage);
                connector.Limits.TokensPerDay = RemoteJson.Long(limits, "tokensPerDay", RemoteLimits.DefaultTokensPerDay);
                connector.Limits.MessagesPerHour = RemoteJson.Long(limits, "messagesPerHour", RemoteLimits.DefaultMessagesPerHour);
                connector.Limits.StaleMinutes = RemoteLimits.ClampStale(RemoteJson.Long(limits, "staleMinutes", RemoteLimits.DefaultStaleMinutes));
            }
            if (json["pairing"] is JObject pairing)
            {
                if (RemoteJson.ParseDate(RemoteJson.Str(pairing, "expiresAt")) is not DateTimeOffset expires
                    || pairing["hash"] is not JValue { Value: string hash } || pairing["tries"]?.Type != JTokenType.Integer) return null;
                connector.Pairing = new RemotePairing { Hash = hash, ExpiresAt = expires, Tries = (int)pairing["tries"]! };
            }
            return connector;
        }
    }

    /// <summary>
    /// <c>connectors.json</c>: read-modify-write under a cross-process lock file with an atomic replace, so several VS windows can edit
    /// the same list; every change reloads the file first.
    /// </summary>
    internal sealed class RemoteChannelStore
    {
        public const string SecretPurpose = "POMP.RemoteChannels.v1";

        private readonly IPompLogger _logger;
        private readonly object _gate = new object();

        public RemoteChannelStore(string folder, IPompLogger logger)
        {
            Folder = folder;
            FilePath = Path.Combine(folder, "connectors.json");
            _logger = logger;
        }

        public string Folder { get; }

        public string FilePath { get; }

        public bool Exists => File.Exists(FilePath);

        /// <summary>How long a read or change waits for another window's lock on the file before it gives up.</summary>
        public TimeSpan LockTimeout { get; set; } = TimeSpan.FromSeconds(3);

        /// <summary>
        /// The connectors on disk; null when the file cannot be read or stays locked by another window (the caller keeps what it had
        /// and tries again later).
        /// </summary>
        public List<RemoteConnector>? Load()
        {
            lock (_gate)
            {
                if (!File.Exists(FilePath)) return new List<RemoteConnector>();
                try
                {
                    using (RemoteFileLock.Acquire(FilePath + ".lock", LockTimeout))
                        return LoadUnlocked();
                }
                catch (RemoteStoreBusyException)
                {
                    _logger.Warn("Remote channels: connectors.json stayed locked by another window.");
                    return null;
                }
            }
        }

        /// <summary>
        /// Applies <paramref name="change"/> to a fresh copy of the file; it returns an error (nothing written) or null. Throws on I/O
        /// failure, <see cref="RemoteStoreBusyException"/> when another window keeps the file locked.
        /// </summary>
        public string? Mutate(Func<List<RemoteConnector>, string?> change, out List<RemoteConnector> result)
        {
            lock (_gate)
            {
                Directory.CreateDirectory(Folder);
                using (RemoteFileLock.Acquire(FilePath + ".lock", LockTimeout))
                {
                    var connectors = LoadUnlocked();
                    if (connectors == null)
                    {
                        result = new List<RemoteConnector>();
                        return RemoteChannelTexts.StoreUnreadable;
                    }
                    var error = change(connectors);
                    result = connectors;
                    if (error != null) return error;
                    var json = new JObject { ["connectors"] = new JArray(connectors.Select(c => c.ToJson())) };
                    AtomicFile.WriteAllText(FilePath, json.ToString(Formatting.Indented));
                    return null;
                }
            }
        }

        private List<RemoteConnector>? LoadUnlocked()
        {
            try
            {
                var json = RemoteJson.ReadFile(FilePath);
                if (json == null) return new List<RemoteConnector>();
                if (json["connectors"] is not JArray array) throw new InvalidDataException("Invalid connector store.");
                var list = new List<RemoteConnector>(array.Count);
                var ids = new HashSet<string>(StringComparer.Ordinal);
                foreach (var item in array)
                {
                    if (RemoteConnector.FromJson(item as JObject) is not RemoteConnector connector || !ids.Add(connector.Id))
                        throw new InvalidDataException("Invalid connector.");
                    list.Add(connector);
                }
                return list;
            }
            catch (Exception ex) when (LocalStoreJson.IsReadFailure(ex))
            {
                _logger.Warn("Remote channels: connectors.json could not be read (" + ex.GetType().Name + ").");
                return null;
            }
        }

        /// <summary>DPAPI (current user) with the remote channels purpose, as base64.</summary>
        public static string Protect(string plain) =>
            Convert.ToBase64String(Dpapi.Transform(Encoding.UTF8.GetBytes(plain), false, SecretPurpose));

        /// <summary>The plain secret, or null when the blob cannot be decrypted (another Windows user, a damaged file).</summary>
        public static string? Unprotect(string blob)
        {
            try
            {
                return Encoding.UTF8.GetString(Dpapi.Transform(Convert.FromBase64String(blob), true, SecretPurpose));
            }
            catch (Exception ex) when (ex is FormatException || ex is InvalidOperationException || ex is DllNotFoundException || ex is EntryPointNotFoundException)
            {
                return null;
            }
        }
    }

    /// <summary>Another window kept connectors.json locked longer than the wait: nothing was read or written.</summary>
    internal sealed class RemoteStoreBusyException : IOException
    {
        public RemoteStoreBusyException()
            : base("connectors.json is locked by another window.")
        {
        }
    }

    /// <summary>An exclusive lock file shared by processes. Never proceeds without it: after the wait it throws <see cref="RemoteStoreBusyException"/>.</summary>
    internal static class RemoteFileLock
    {
        public static IDisposable Acquire(string path, TimeSpan timeout)
        {
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            var until = DateTime.UtcNow + timeout;
            while (true)
            {
                try
                {
                    return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    if (DateTime.UtcNow >= until) throw new RemoteStoreBusyException();
                    Thread.Sleep(20);
                }
            }
        }
    }

    internal static class RemoteJson
    {
        private const string Base32 = "abcdefghijklmnopqrstuvwxyz234567";

        public static JObject? ReadFile(string path) => ReadFile(path, forWrite: false, out _);

        public static JObject? ReadFile(string path, bool forWrite, out string? hash)
        {
            hash = null;
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    return forWrite
                        ? LocalStoreJson.Read(path, int.MaxValue, true, out hash)
                        : StoreJson.Read(path, long.MaxValue, 16, FileShare.Read | FileShare.Delete);
                }
                catch (IOException) when (attempt < 4)
                {
                    Thread.Sleep(20 * (attempt + 1));
                }
            }
        }

        public static JObject? Parse(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            using var reader = new JsonTextReader(new StringReader(text)) { MaxDepth = 16, DateParseHandling = DateParseHandling.None };
            return JToken.ReadFrom(reader) as JObject;
        }

        public static void WriteFile(string path, JToken json) => AtomicFile.WriteAllText(path, json.ToString(Formatting.Indented));

        public static string? Str(JObject json, string key)
        {
            var token = json[key];
            if (token == null || token.Type == JTokenType.Null) return null;
            return token.Type == JTokenType.String ? (string?)token : token.ToString(Formatting.None);
        }

        public static bool Bool(JObject json, string key, bool fallback)
        {
            var token = json[key];
            if (token == null) return fallback;
            if (token.Type == JTokenType.Boolean) return (bool)token;
            if (token.Type == JTokenType.String && bool.TryParse((string?)token, out var value)) return value;
            return fallback;
        }

        public static long Long(JObject json, string key, long fallback)
        {
            var token = json[key];
            if (token == null) return fallback;
            if (token.Type == JTokenType.Integer) return (long)token;
            if (token.Type == JTokenType.Float) return (long)(double)token;
            if (token.Type == JTokenType.String && long.TryParse((string?)token, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)) return value;
            return fallback;
        }

        public static string? Date(DateTimeOffset? value) => value?.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture);

        public static DateTimeOffset? ParseDate(string? text) =>
            DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var value) ? value : (DateTimeOffset?)null;

        public static JObject Target(RemoteTarget target) => new JObject { ["kind"] = target.Kind, ["id"] = target.Id };

        public static RemoteTarget? ParseTarget(JObject? json)
        {
            if (json == null) return null;
            var kind = Str(json, "kind");
            if (kind != RemoteTargetKind.Main && kind != RemoteTargetKind.Agent && kind != RemoteTargetKind.Team) return null;
            var id = Str(json, "id");
            if (kind == RemoteTargetKind.Main) return new RemoteTarget { Kind = kind };
            return string.IsNullOrWhiteSpace(id) ? null : new RemoteTarget { Kind = kind!, Id = id!.Trim() };
        }

        /// <summary><paramref name="prefix"/> + <paramref name="length"/> random lowercase base32 characters.</summary>
        public static string NewId(string prefix, int length) => prefix + RandomBase32(length, upper: false);

        public static string RandomBase32(int length, bool upper)
        {
            var bytes = new byte[length];
            using (var random = RandomNumberGenerator.Create()) random.GetBytes(bytes);
            var text = new char[length];
            for (var i = 0; i < length; i++)
            {
                var c = Base32[bytes[i] & 31];
                text[i] = upper ? char.ToUpperInvariant(c) : c;
            }
            return new string(text);
        }

        public static string Sha256(string text)
        {
            using var sha = SHA256.Create();
            var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(text));
            var hex = new StringBuilder(hash.Length * 2);
            foreach (var b in hash) hex.Append(b.ToString("x2", CultureInfo.InvariantCulture));
            return hex.ToString();
        }
    }
}
