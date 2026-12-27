using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Pomp.Adapters;
using Pomp.Json;
using Pomp.Ui;

namespace Pomp.Features
{
    // irc:relay is deliberately absent from OMP's model/session history. Keep UI observations in
    // POMP's project-local data instead: no second writer to the engine journal, no logging prompt.
    // A conversation's journal also holds the requests its team members were given, for their next run.
    internal static class TeamMessageJournal
    {
        private const int ReplayBytes = 4 * 1024 * 1024;
        /// <summary>Characters of one remembered request, report or message, and of all a member remembers.</summary>
        private const int EntryChars = 2000, HistoryChars = 8000;
        private static readonly Encoding Utf8 = new UTF8Encoding(false);
        // Members working side by side write at once.
        private static readonly object WriteSync = new object();

        private static string FileName(string root, string session)
        {
            var normalized = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (Path.DirectorySeparatorChar == '\\') normalized = normalized.ToUpperInvariant();
            return Path.Combine(ProjectData.LocalFolder(root), "team-messages", ContentHash.Compute(normalized + "\0" + session) + ".ndjson");
        }

        internal static void Append(string root, string session, ChatTeamMessagePayload message) =>
            Write(root, session, PompJson.ToJObject(message));

        /// <summary>The request these members of the team were given. Not a chat message: <see cref="Read"/> skips it.</summary>
        internal static void AppendRequest(string root, string session, string team, IReadOnlyList<string> members, string request) =>
            Write(root, session, new JObject { ["teamId"] = team, ["members"] = new JArray(members), ["request"] = Clip(request) });

        private static string Clip(string text) => text.Length <= EntryChars ? text : text.Substring(0, EntryChars);

        private static void Write(string root, string session, JObject row)
        {
            var path = FileName(root, session);
            ProjectData.CheckDirectPath(path);
            ProjectData.Prepare(root);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var bytes = Utf8.GetBytes(row.ToString(Formatting.None) + "\n");
            lock (WriteSync)
            {
                using var file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
                if (file.Length > 0)
                {
                    file.Seek(-1, SeekOrigin.End);
                    // A killed writer may have left an incomplete JSON line. Isolate it from this one.
                    if (file.ReadByte() != '\n') file.WriteByte((byte)'\n');
                }
                file.Write(bytes, 0, bytes.Length);
            }
        }

        internal static Queue<ChatTeamMessagePayload> Read(string root, string session, string team, int limit)
        {
            var records = new Queue<ChatTeamMessagePayload>();
            foreach (var line in Lines(root, session))
            {
                try
                {
                    var row = PompJson.ParseObject(line);
                    if (row["timestamp"]?.Type != JTokenType.Integer || (long)row["timestamp"]! <= 0
                        || (string?)row["teamId"] != team || !Guid.TryParseExact((string?)row["id"], "N", out _)
                        || row["from"]?.Type != JTokenType.String || row["to"]?.Type != JTokenType.String || row["text"]?.Type != JTokenType.String) continue;
                    var message = PompJson.ToObject<ChatTeamMessagePayload>(row)!;
                    if (records.Count == limit) records.Dequeue();
                    records.Enqueue(message);
                }
                catch (Exception ex) when (ex is JsonException || ex is ArgumentException || ex is OverflowException || ex is InvalidCastException)
                { /* A torn or malformed row is not a message. Leave the remaining transcript intact. */ }
            }
            return records;
        }

        /// <summary>
        /// For each of <paramref name="roles"/>, what it was asked, reported and exchanged with teammates in this team's earlier
        /// requests of the conversation: oldest first, the newest that fit. A role without any has no entry.
        /// </summary>
        internal static Dictionary<string, string> ReadHistory(string root, string session, string team, IReadOnlyList<string> roles)
        {
            var entries = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            foreach (var role in roles) entries[role] = new List<string>();
            static string? Text(JToken? value) => value is JValue { Type: JTokenType.String } text ? (string?)text : null;
            void Add(string? role, string prefix, string text)
            {
                if (role != null && entries.TryGetValue(role, out var list)) list.Add(prefix + Clip(text));
            }
            foreach (var line in Lines(root, session))
            {
                JObject row;
                try { row = PompJson.ParseObject(line); }
                catch (Exception ex) when (ex is JsonException || ex is ArgumentException || ex is OverflowException || ex is InvalidCastException)
                { continue; }
                if (Text(row["teamId"]) != team) continue;
                if (Text(row["request"]) is string request && row["members"] is JArray members)
                    foreach (var member in members) Add(Text(member), "The user asked: ", request);
                else if (Text(row["text"]) is string text && Text(row["fromRole"]) is string from)
                {
                    if (Text(row["toRole"]) is string to)
                    {
                        Add(from, "You told " + to + ": ", text);
                        Add(to, from + " told you: ", text);
                    }
                    else Add(from, "You reported: ", text);
                }
            }
            var history = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var pair in entries)
            {
                var first = pair.Value.Count;
                for (var size = 0; first > 0 && (size += pair.Value[first - 1].Length + 1) <= HistoryChars; first--) { }
                if (first < pair.Value.Count) history[pair.Key] = string.Join("\n", pair.Value.GetRange(first, pair.Value.Count - first));
            }
            return history;
        }

        private static IEnumerable<string> Lines(string root, string session)
        {
            var path = FileName(root, session);
            ProjectData.CheckDirectPath(path);
            if (!File.Exists(path)) yield break;
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var tail = Math.Max(0, file.Length - ReplayBytes);
            file.Position = tail > 0 ? tail - 1 : 0;
            using var reader = new StreamReader(file, Utf8);
            if (tail > 0) reader.ReadLine(); // May begin inside a UTF-8 sequence or JSON record.
            string? line;
            while ((line = reader.ReadLine()) != null) yield return line;
        }

        internal static void Forget(string root, string session)
        {
            var path = FileName(root, session);
            ProjectData.CheckDirectPath(path);
            if (File.Exists(path)) File.Delete(path);
        }
    }
}
