using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Pomp.Features.RemoteChannels
{
    /// <summary>
    /// <c>usage/&lt;id&gt;.json</c>: a connector's tokens and messages of the local day, and the run messages of the last hour
    /// (docs/remote-channels.md "한도").
    /// </summary>
    internal sealed class RemoteUsage
    {
        /// <summary>The local day, yyyy-MM-dd.</summary>
        public string Day { get; set; } = "";
        public long Tokens { get; set; }
        public long Messages { get; set; }
        public DateTimeOffset? LastAt { get; set; }

        /// <summary>When each run message of the last hour was accepted.</summary>
        public List<DateTimeOffset> Recent { get; } = new List<DateTimeOffset>();

        public static string LocalDay(DateTimeOffset now) =>
            TimeZoneInfo.ConvertTime(now, TimeZoneInfo.Local).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        /// <summary>The usage as of <paramref name="now"/>: a new day starts from zero; messages older than an hour drop out of <see cref="Recent"/>.</summary>
        public static RemoteUsage Load(string path, DateTimeOffset now)
        {
            var usage = new RemoteUsage { Day = LocalDay(now) };
            JObject? json;
            try
            {
                json = RemoteJson.ReadFile(path);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is JsonException)
            {
                json = null;
            }
            if (json == null) return usage;
            usage.LastAt = RemoteJson.ParseDate(RemoteJson.Str(json, "lastAt"));
            if (RemoteJson.Str(json, "day") == usage.Day)
            {
                usage.Tokens = Math.Max(0, RemoteJson.Long(json, "tokens", 0));
                usage.Messages = Math.Max(0, RemoteJson.Long(json, "messages", 0));
            }
            if (json["recent"] is JArray recent)
                foreach (var item in recent)
                    if (item.Type == JTokenType.String && RemoteJson.ParseDate((string?)item) is DateTimeOffset at && now - at < TimeSpan.FromHours(1) && at <= now + TimeSpan.FromMinutes(5))
                        usage.Recent.Add(at);
            return usage;
        }

        public void Save(string path) =>
            RemoteJson.WriteFile(path, new JObject
            {
                ["day"] = Day,
                ["tokens"] = Tokens,
                ["messages"] = Messages,
                ["lastAt"] = RemoteJson.Date(LastAt),
                ["recent"] = new JArray(Recent.Select(at => (object)(RemoteJson.Date(at) ?? "")).ToArray()),
            });

        public JObject ToState() => new JObject
        {
            ["day"] = Day,
            ["tokens"] = Tokens,
            ["messages"] = Messages,
            ["lastAt"] = RemoteJson.Date(LastAt),
        };
    }
}
