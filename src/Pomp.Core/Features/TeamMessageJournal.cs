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
    internal static class TeamMessageJournal
    {
        private const int ReplayBytes = 4 * 1024 * 1024;
        private static readonly Encoding Utf8 = new UTF8Encoding(false);

        private static string FileName(string root, string session)
        {
            var normalized = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (Path.DirectorySeparatorChar == '\\') normalized = normalized.ToUpperInvariant();
            return Path.Combine(ProjectData.LocalFolder(root), "team-messages", ContentHash.Compute(normalized + "\0" + session) + ".ndjson");
        }

        internal static void Append(string root, string session, ChatTeamMessagePayload message)
        {
            var path = FileName(root, session);
            CheckpointStore.CheckDirectPath(path);
            ProjectData.Prepare(root);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var bytes = Utf8.GetBytes(PompJson.ToJObject(message).ToString(Formatting.None) + "\n");
            using var file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
            if (file.Length > 0)
            {
                file.Seek(-1, SeekOrigin.End);
                // A killed writer may have left an incomplete JSON line. Isolate it from this one.
                if (file.ReadByte() != '\n') file.WriteByte((byte)'\n');
            }
            file.Write(bytes, 0, bytes.Length);
        }

        internal static Queue<ChatTeamMessagePayload> Read(string root, string session, string team, int limit)
        {
            var records = new Queue<ChatTeamMessagePayload>();
            var path = FileName(root, session);
            CheckpointStore.CheckDirectPath(path);
            if (!File.Exists(path)) return records;
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var tail = Math.Max(0, file.Length - ReplayBytes);
            file.Position = tail > 0 ? tail - 1 : 0;
            using var reader = new StreamReader(file, Utf8);
            if (tail > 0) reader.ReadLine(); // May begin inside a UTF-8 sequence or JSON record.
            string? line;
            while ((line = reader.ReadLine()) != null)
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

        internal static void Forget(string root, string session)
        {
            var path = FileName(root, session);
            CheckpointStore.CheckDirectPath(path);
            if (File.Exists(path)) File.Delete(path);
        }
    }
}
