using System;
using System.IO;
using System.Text;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Pomp.Features.RemoteChannels
{
    /// <summary>
    /// <c>leases/&lt;id&gt;.json</c> (docs/remote-channels.md "리스"): which window runs a connector. The owner renews it every 10 s; after
    /// 30 s without renewal any window may take it. A window that wants it writes a takeover request; the owner stops its adapter and
    /// releases the lease on its next renewal, keeping the request so only the requester takes it.
    /// </summary>
    internal sealed class RemoteLeaseRecord
    {
        public int Pid { get; set; }

        /// <summary>The owning hub's GUID; empty when nobody owns it (only a takeover request is left).</summary>
        public string Window { get; set; } = "";
        public string Label { get; set; } = "";
        public DateTimeOffset Since { get; set; }
        public DateTimeOffset Heartbeat { get; set; }

        public string? TakeoverWindow { get; set; }
        public string? TakeoverLabel { get; set; }
        public DateTimeOffset? TakeoverAt { get; set; }

        public bool HasOwner => Window.Length > 0;

        public bool HasTakeover => !string.IsNullOrEmpty(TakeoverWindow);

        public RemoteLeaseRecord Clone() => (RemoteLeaseRecord)MemberwiseClone();

        public JObject ToJson() => new JObject
        {
            ["pid"] = Pid,
            ["window"] = Window,
            ["label"] = Label,
            ["since"] = RemoteJson.Date(Since),
            ["heartbeat"] = RemoteJson.Date(Heartbeat),
            ["takeover"] = HasTakeover ? new JObject { ["window"] = TakeoverWindow, ["label"] = TakeoverLabel, ["at"] = RemoteJson.Date(TakeoverAt) } : null,
        };

        public static RemoteLeaseRecord? FromJson(JObject? json)
        {
            if (json == null) return null;
            var record = new RemoteLeaseRecord
            {
                Pid = (int)RemoteJson.Long(json, "pid", 0),
                Window = RemoteJson.Str(json, "window") ?? "",
                Label = RemoteJson.Str(json, "label") ?? "",
                Since = RemoteJson.ParseDate(RemoteJson.Str(json, "since")) ?? DateTimeOffset.MinValue,
                Heartbeat = RemoteJson.ParseDate(RemoteJson.Str(json, "heartbeat")) ?? DateTimeOffset.MinValue,
            };
            if (json["takeover"] is JObject takeover)
            {
                record.TakeoverWindow = RemoteJson.Str(takeover, "window");
                record.TakeoverLabel = RemoteJson.Str(takeover, "label");
                record.TakeoverAt = RemoteJson.ParseDate(RemoteJson.Str(takeover, "at"));
            }
            return record.HasOwner || record.HasTakeover ? record : null;
        }
    }

    internal static class RemoteLeaseFile
    {
        /// <summary>
        /// Reads the lease under an exclusive handle, lets <paramref name="change"/> decide, and writes its result unless it returned the
        /// very instance it got (null = no lease). Returns the lease as it now is.
        /// </summary>
        public static RemoteLeaseRecord? Update(string path, Func<RemoteLeaseRecord?, RemoteLeaseRecord?> change)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var stream = Open(path);
            var current = ReadFrom(stream);
            var next = change(current);
            if (ReferenceEquals(next, current)) return current;
            stream.Position = 0;
            stream.SetLength(0);
            if (next != null)
            {
                var bytes = new UTF8Encoding(false).GetBytes(next.ToJson().ToString(Formatting.Indented));
                stream.Write(bytes, 0, bytes.Length);
            }
            stream.Flush(true);
            return next;
        }

        public static RemoteLeaseRecord? Read(string path)
        {
            if (!File.Exists(path)) return null;
            using var stream = Open(path);
            return ReadFrom(stream);
        }

        private static FileStream Open(string path)
        {
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                }
                catch (Exception ex) when ((ex is IOException || ex is UnauthorizedAccessException) && attempt < 100)
                {
                    Thread.Sleep(20);
                }
            }
        }

        private static RemoteLeaseRecord? ReadFrom(FileStream stream)
        {
            if (stream.Length == 0 || stream.Length > 64 * 1024) return null;
            var bytes = new byte[stream.Length];
            var read = 0;
            while (read < bytes.Length)
            {
                var n = stream.Read(bytes, read, bytes.Length - read);
                if (n <= 0) break;
                read += n;
            }
            try
            {
                return RemoteLeaseRecord.FromJson(RemoteJson.Parse(Encoding.UTF8.GetString(bytes, 0, read)));
            }
            catch (JsonException)
            {
                return null; // A torn write: nobody owns it.
            }
        }
    }
}
