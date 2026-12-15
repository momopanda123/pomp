using System;
using System.Collections.Generic;
using System.IO;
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
    internal static class RemoteSessionMap
    {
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

        public static Dictionary<string, RemoteSessionEntry> Load(string path)
        {
            var map = new Dictionary<string, RemoteSessionEntry>(StringComparer.Ordinal);
            JObject? json;
            try
            {
                json = RemoteJson.ReadFile(path);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is JsonException)
            {
                return map;
            }
            if (json == null) return map;
            foreach (var property in json.Properties())
            {
                if (!(property.Value is JObject entry)) continue;
                map[property.Name] = new RemoteSessionEntry
                {
                    SessionId = RemoteJson.Str(entry, "sessionId"),
                    Target = RemoteJson.ParseTarget(entry["target"] as JObject) ?? new RemoteTarget(),
                    Title = RemoteJson.Str(entry, "title"),
                    UpdatedAt = RemoteJson.ParseDate(RemoteJson.Str(entry, "updatedAt")),
                    Override = RemoteJson.ParseTarget(entry["override"] as JObject),
                };
            }
            return map;
        }

        public static void Save(string path, Dictionary<string, RemoteSessionEntry> map)
        {
            var json = new JObject();
            foreach (var pair in map)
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
            RemoteJson.WriteFile(path, json);
        }
    }
}
