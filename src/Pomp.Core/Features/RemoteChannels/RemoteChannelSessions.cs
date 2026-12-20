using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Pomp.Features.RemoteChannels
{
    /// <summary>One room's (or thread's) conversation: which POMP conversation it continues, with whom, and the room's own target.</summary>
    internal sealed class RemoteSessionEntry
    {
        public string? SessionId { get; set; }
        public RemoteTarget Target { get; set; } = new RemoteTarget();
        public string? Title { get; set; }
        public DateTimeOffset? UpdatedAt { get; set; }

        /// <summary>The target chosen with /agent, /team or /main; wins over routes and the default.</summary>
        public RemoteTarget? Override { get; set; }
    }

    /// <summary>
    /// <c>sessions/&lt;connector&gt;/&lt;sha256(lowercase full root)&gt;.json</c>: <c>{ key: { sessionId, target, title, updatedAt, override } }</c>,
    /// keys by the connector's session policy (room:&lt;room&gt;, thread:&lt;room&gt;/&lt;thread&gt;, shared).
    /// </summary>
    internal sealed class RemoteSessionMap
    {
        private readonly string _path;
        private readonly string? _sourceHash;

        // Keep the exact bytes' hash (or absence) with the edit, even while the host accepts a delivery.
        private RemoteSessionMap(string path)
        {
            _path = path;
            Entries = Parse(RemoteJson.ReadFile(path, forWrite: true, out _sourceHash));
        }

        public Dictionary<string, RemoteSessionEntry> Entries { get; }
        public static string PathFor(string folder, string connectorId, string root) =>
            Path.Combine(folder, "sessions", connectorId, RemoteJson.Sha256(NormalizeRoot(root).ToLowerInvariant()) + ".json");

        public static string NormalizeRoot(string root)
        {
            try
            {
                return Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
            catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException)
            {
                return root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
        }

        public static bool SameRoot(string? a, string? b) =>
            a != null && b != null && string.Equals(NormalizeRoot(a), NormalizeRoot(b), StringComparison.OrdinalIgnoreCase);

        public static RemoteSessionMap LoadForEdit(string path) => new RemoteSessionMap(path);

        public static Dictionary<string, RemoteSessionEntry> Load(string path) => Parse(RemoteJson.ReadFile(path));

        private static Dictionary<string, RemoteSessionEntry> Parse(JObject? json)
        {
            var map = new Dictionary<string, RemoteSessionEntry>(StringComparer.Ordinal);
            if (json == null) return map;
            foreach (var property in json.Properties())
            {
                if (property.Value is not JObject entry || RemoteJson.ParseTarget(entry["target"] as JObject) is not RemoteTarget target
                    || entry["sessionId"]?.Type is not (null or JTokenType.Null or JTokenType.String)
                    || entry["title"]?.Type is not (null or JTokenType.Null or JTokenType.String))
                    throw new InvalidDataException("Invalid remote session.");
                var selection = RemoteJson.ParseTarget(entry["override"] as JObject);
                if (selection == null && entry["override"]?.Type is not (null or JTokenType.Null))
                    throw new InvalidDataException("Invalid remote session target.");
                map[property.Name] = new RemoteSessionEntry
                {
                    SessionId = RemoteJson.Str(entry, "sessionId"),
                    Target = target,
                    Title = RemoteJson.Str(entry, "title"),
                    UpdatedAt = RemoteJson.ParseDate(RemoteJson.Str(entry, "updatedAt")),
                    Override = selection,
                };
            }
            return map;
        }

        public void Save()
        {
            var json = new JObject();
            foreach (var pair in Entries)
            {
                json[pair.Key] = new JObject
                {
                    ["sessionId"] = pair.Value.SessionId,
                    ["target"] = RemoteJson.Target(pair.Value.Target),
                    ["title"] = pair.Value.Title,
                    ["updatedAt"] = RemoteJson.Date(pair.Value.UpdatedAt),
                    ["override"] = pair.Value.Override == null ? null : RemoteJson.Target(pair.Value.Override),
                };
            }
            var payload = json.ToString(Formatting.Indented);
            if (_sourceHash == null) ToolResourceFiles.WriteNew(_path, Encoding.UTF8.GetBytes(payload));
            else LocalStoreJson.Write(_path, payload, int.MaxValue, _sourceHash);
        }
    }
}
