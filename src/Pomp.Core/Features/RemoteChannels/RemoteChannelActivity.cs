using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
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
            ["at"] = RemoteJson.Date(At),
            ["connector"] = Connector,
            ["level"] = Level,
            ["kind"] = Kind,
            ["user"] = User,
            ["room"] = Room,
            ["text"] = Text,
        };

        public static RemoteActivityEntry? FromJson(JObject? json)
        {
            if (json == null || !(RemoteJson.ParseDate(RemoteJson.Str(json, "at")) is DateTimeOffset at)) return null;
            return new RemoteActivityEntry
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
                _latest.AddFirst(entry);
                while (_latest.Count > MemoryLimit) _latest.RemoveLast();
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                    Append(entry.ToJson().ToString(Formatting.None) + "\n");
                    if (++_appended >= 50)
                    {
                        _appended = 0;
                        Trim();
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

        public void Clear()
        {
            lock (_gate)
            {
                _latest.Clear();
                _loaded = true;
                try
                {
                    if (File.Exists(_path)) File.Delete(_path);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    _logger.Debug("Remote channels: activity not cleared (" + ex.GetType().Name + ").");
                }
            }
        }

        private void EnsureLoaded()
        {
            if (_loaded) return;
            _loaded = true;
            if (!File.Exists(_path)) return;
            try
            {
                var lines = ReadLines();
                foreach (var line in lines.Skip(Math.Max(0, lines.Count - MemoryLimit)))
                {
                    RemoteActivityEntry? entry = null;
                    try { entry = RemoteActivityEntry.FromJson(RemoteJson.Parse(line)); }
                    catch (JsonException) { }
                    if (entry != null) _latest.AddFirst(entry);
                }
                if (lines.Count > FileLimit) Trim();
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                _logger.Debug("Remote channels: activity not read (" + ex.GetType().Name + ").");
            }
        }

        private List<string> ReadLines() =>
            File.ReadAllLines(_path, Encoding.UTF8).Where(line => line.Trim().Length > 0).ToList();

        private void Append(string line)
        {
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    File.AppendAllText(_path, line, new UTF8Encoding(false));
                    return;
                }
                catch (IOException) when (attempt < 4)
                {
                    Thread.Sleep(20 * (attempt + 1)); // Another window appends right now.
                }
            }
        }

        private void Trim()
        {
            var lines = ReadLines();
            if (lines.Count <= FileLimit) return;
            AtomicFile.WriteAllText(_path, string.Join("\n", lines.Skip(lines.Count - FileLimit)) + "\n");
        }
    }
}
