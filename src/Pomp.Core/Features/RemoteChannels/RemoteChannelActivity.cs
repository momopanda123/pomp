using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Pomp.Diagnostics;
using Pomp.Internal;

namespace Pomp.Features.RemoteChannels
{
    internal static class RemoteActivityKind
    {
        public const string Message = "message";
        public const string Command = "command";
        public const string Approval = "approval";
        public const string Pair = "pair";
        public const string State = "state";
        public const string Limit = "limit";
        public const string Stale = "stale";
        public const string Denied = "denied";
    }

    internal sealed class RemoteActivityEntry
    {
        public RemoteActivityEntry(string? id = null) => Id = id ?? Guid.NewGuid().ToString("N");

        public string Id { get; }
        public DateTimeOffset At { get; set; }
        public string Connector { get; set; } = "";
        /// <summary>info, warn or error.</summary>
        public string Level { get; set; } = "info";
        public string Kind { get; set; } = RemoteActivityKind.Message;
        public string? User { get; set; }
        public string? Room { get; set; }
        /// <summary>At most 80 characters; never a secret.</summary>
        public string? Text { get; set; }

        public JObject ToJson() => new JObject
        {
            ["id"] = Id,
            ["at"] = RemoteJson.Date(At),
            ["connector"] = Connector,
            ["level"] = Level,
            ["kind"] = Kind,
            ["user"] = User,
            ["room"] = Room,
            ["text"] = Text,
        };

        public static string? ReadId(JObject? json) =>
            json?["id"] is JValue { Value: string id } && !string.IsNullOrWhiteSpace(id) ? id : null;

        public static RemoteActivityEntry? FromJson(JObject json, string? id)
        {
            if (!(RemoteJson.ParseDate(RemoteJson.Str(json, "at")) is DateTimeOffset at)) return null;
            return new RemoteActivityEntry(id)
            {
                At = at,
                Connector = RemoteJson.Str(json, "connector") ?? "",
                Level = RemoteJson.Str(json, "level") ?? "info",
                Kind = RemoteJson.Str(json, "kind") ?? RemoteActivityKind.Message,
                User = RemoteJson.Str(json, "user"),
                Room = RemoteJson.Str(json, "room"),
                Text = RemoteJson.Str(json, "text"),
            };
        }
    }

    /// <summary>The Remote tab's activity list: the latest entries in memory, <c>activity.jsonl</c> on disk (latest 500 lines).</summary>
    internal sealed class RemoteChannelActivity
    {
        public const int MemoryLimit = 100;
        public const int FileLimit = 500;
        public const int TextLimit = 80;

        private readonly string _path;
        private readonly IPompLogger _logger;
        private readonly object _gate = new object();
        private readonly LinkedList<RemoteActivityEntry> _latest = new LinkedList<RemoteActivityEntry>();
        private bool _loaded;
        private int _appended;

        public RemoteChannelActivity(string folder, IPompLogger logger)
        {
            _path = Path.Combine(folder, "activity.jsonl");
            _logger = logger;
        }

        public static string? Clip(string? text)
        {
            if (text == null) return null;
            var line = text.Replace("\r", " ").Replace("\n", " ").Trim();
            if (line.Length <= TextLimit) return line;
            var cut = TextLimit - 1;
            if (char.IsHighSurrogate(line[cut - 1])) cut--;
            return line.Substring(0, cut) + "…";
        }

        public void Add(RemoteActivityEntry entry)
        {
            entry.Text = Clip(entry.Text);
            lock (_gate)
            {
                EnsureLoaded();
                _loaded = true; // Keep this live entry even if the initial disk read failed.
                _latest.AddFirst(entry);
                while (_latest.Count > MemoryLimit) _latest.RemoveLast();
                try
                {
                    using var fileLock = LockFile();
                    File.AppendAllText(_path, entry.ToJson().ToString(Formatting.None) + "\n", new UTF8Encoding(false));
                    if (++_appended >= 50)
                    {
                        _appended = 0;
                        var lines = ReadLines();
                        if (lines.Count > FileLimit) WriteLines(lines.Skip(lines.Count - FileLimit));
                    }
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    _logger.Debug("Remote channels: activity not written (" + ex.GetType().Name + ").");
                }
            }
        }

        /// <summary>Newest first.</summary>
        public IReadOnlyList<RemoteActivityEntry> Latest()
        {
            lock (_gate)
            {
                EnsureLoaded();
                return _latest.ToList();
            }
        }

        public void Clear(JToken? ids = null)
        {
            lock (_gate)
            {
                // The Messenger tab omits ids. Explicit null, malformed and empty selections never mean "all".
                if (ids != null)
                {
                    if (ids is not JArray selected || selected.Count == 0 ||
                        selected.Any(id => id.Type != JTokenType.String || string.IsNullOrWhiteSpace((string?)id))) return;
                    var targets = new HashSet<string>(selected.Select(id => (string)id!), StringComparer.Ordinal);
                    targets.IntersectWith(_latest.Select(entry => entry.Id));
                    if (targets.Count == 0) return;
                    RemoveSelected(targets);
                    return;
                }
                using var fileLock = LockFile();
                File.Delete(_path);
                _latest.Clear();
                _loaded = true;
            }
        }

        private void RemoveSelected(HashSet<string> targets)
        {
            using (LockFile())
            {
                if (File.Exists(_path))
                {
                    // Read the full current file, not this window's snapshot: it can omit both ends.
                    var lines = ReadLines();
                    if (lines.RemoveAll(line => RemoteActivityEntry.ReadId(ParseLine(line)) is string id && targets.Contains(id)) > 0)
                        WriteLines(lines);
                }
            }
            // Keep the snapshot intact if replacing the file failed.
            for (var node = _latest.First; node != null;)
            {
                var next = node.Next;
                if (targets.Contains(node.Value.Id)) _latest.Remove(node);
                node = next;
            }
        }

        private void EnsureLoaded()
        {
            if (_loaded) return;
            _loaded = true;
            if (!File.Exists(_path)) return;
            try
            {
                using var fileLock = LockFile();
                var lines = ReadLines();
                var changed = lines.Count > FileLimit;
                if (changed) lines.RemoveRange(0, lines.Count - FileLimit);
                var seen = new HashSet<string>(StringComparer.Ordinal);
                for (var i = 0; i < lines.Count; i++)
                {
                    var json = ParseLine(lines[i]);
                    if (json == null) continue;
                    var id = RemoteActivityEntry.ReadId(json);
                    if (id != null && !seen.Add(id)) id = null;
                    if (i < lines.Count - MemoryLimit) continue;
                    var entry = RemoteActivityEntry.FromJson(json, id);
                    if (entry == null) continue;
                    // Give even identical legacy lines distinct IDs before another window can read them.
                    if (id == null)
                    {
                        json["id"] = entry.Id;
                        lines[i] = json.ToString(Formatting.None);
                        changed = true;
                    }
                    _latest.AddFirst(entry);
                }
                if (changed) WriteLines(lines);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                // A failed migration must not expose IDs that another window cannot resolve.
                _latest.Clear();
                _loaded = false;
                _logger.Debug("Remote channels: activity not read (" + ex.GetType().Name + ").");
            }
        }

        private List<string> ReadLines() =>
            File.ReadAllLines(_path, Encoding.UTF8).Where(line => line.Trim().Length > 0).ToList();

        private static JObject? ParseLine(string line)
        {
            try { return RemoteJson.Parse(line); }
            catch (JsonException) { return null; }
        }

        // All windows must serialize appends with read/replace, including migration and retention.
        private IDisposable LockFile() => RemoteFileLock.Acquire(_path + ".lock", TimeSpan.FromSeconds(3));

        private void WriteLines(IEnumerable<string> lines) =>
            AtomicFile.WriteAllText(_path, string.Join("\n", lines) + "\n");
    }
}
