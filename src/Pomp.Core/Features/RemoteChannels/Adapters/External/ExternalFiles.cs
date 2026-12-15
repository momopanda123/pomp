using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Pomp.Hosting;

namespace Pomp.Features.RemoteChannels.Adapters.External
{
    /// <summary>
    /// Where an external adapter's attachments may come from. A <c>path</c> is a plain local file (only a local stdio adapter may name
    /// one: a UNC path would make Windows authenticate to that server). A <c>url</c> must not reach this PC or link-local addresses
    /// (cloud metadata), and private networks only when the connector allows them; every redirect hop is checked again.
    /// </summary>
    internal static class ExternalFiles
    {
        /// <summary>The largest attachment, in bytes.</summary>
        public const long MaxFileBytes = 20L * 1024 * 1024;

        private const int MaxRedirects = 3;
        private static readonly Lazy<HttpClient> Downloads = new Lazy<HttpClient>(() => ChannelHttp.Create(TimeSpan.FromMinutes(5)));

        /// <summary>A fully qualified path on a local drive (<c>C:\…</c>), or null for UNC, device, relative, drive-relative and network-drive paths.</summary>
        public static string? LocalPath(string path)
        {
            if (path.IndexOf('\0') >= 0) return null;
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return path.StartsWith("/", StringComparison.Ordinal) && !path.StartsWith("//", StringComparison.Ordinal) ? path : null;
            if (path.Length < 3 || !char.IsLetter(path[0]) || path[0] > 'z' || path[1] != ':' || (path[2] != '\\' && path[2] != '/')) return null;
            string full;
            try
            {
                full = Path.GetFullPath(path);
                if (full.Length < 3 || full[1] != ':' || char.ToUpperInvariant(full[0]) != char.ToUpperInvariant(path[0])) return null;
                // A mapped network drive is a UNC share under a letter.
                if (new DriveInfo(full.Substring(0, 1)).DriveType == DriveType.Network) return null;
            }
            catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException || ex is IOException || ex is UnauthorizedAccessException)
            {
                return null;
            }
            return full;
        }

        /// <summary>Opens a regular local file of at most 20 MB.</summary>
        public static Stream OpenLocal(string path)
        {
            var info = new FileInfo(path);
            if (!info.Exists) throw new FileNotFoundException(PompLanguage.Pick("첨부 파일이 없어요.", "The attachment file does not exist."));
            if (info.Length > MaxFileBytes) throw TooLarge();
            var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
            return new LimitedStream(stream, MaxFileBytes);
        }

        /// <summary>
        /// The address rule for attachment URLs: never unspecified, loopback, link-local, multicast or broadcast; private and
        /// carrier-grade NAT ranges only when <paramref name="privateHosts"/>. IPv4 embedded in IPv6 (mapped, NAT64, 6to4) counts as IPv4.
        /// </summary>
        public static bool IsAllowed(IPAddress address, bool privateHosts)
        {
            if (address.AddressFamily == AddressFamily.InterNetworkV6)
            {
                var b = address.GetAddressBytes();
                var embedded = EmbeddedIPv4(b);
                if (embedded != null) return IsAllowed(embedded, privateHosts);
                if (b.All(x => x == 0)) return false;                                 // ::
                if (IPAddress.IsLoopback(address)) return false;                      // ::1
                if (b[0] == 0xFF) return false;                                       // multicast
                if (b[0] == 0xFE && (b[1] & 0xC0) == 0x80) return false;              // fe80::/10 link-local
                if (b[0] == 0xFE && (b[1] & 0xC0) == 0xC0) return privateHosts;       // fec0::/10 site-local
                if ((b[0] & 0xFE) == 0xFC) return privateHosts;                       // fc00::/7 unique local
                return true;
            }
            if (address.AddressFamily != AddressFamily.InterNetwork) return false;
            var v4 = address.GetAddressBytes();
            switch (v4[0])
            {
                case 0:                                                               // this network, 0.0.0.0
                case 127:                                                             // loopback
                    return false;
                case 10:
                    return privateHosts;
                case 100 when (v4[1] & 0xC0) == 64:                                   // 100.64.0.0/10 carrier-grade NAT
                    return privateHosts;
                case 169 when v4[1] == 254:                                           // link-local, cloud metadata
                    return false;
                case 172 when (v4[1] & 0xF0) == 16:
                    return privateHosts;
                case 192 when v4[1] == 168:
                    return privateHosts;
            }
            return v4[0] < 224;                                                       // multicast, reserved, broadcast
        }

        /// <summary>
        /// GET without credentials and without the client following redirects: the host of every hop is resolved and checked first. A
        /// plain-http hop is then sent to the checked address itself (no second lookup a rebinding DNS could answer differently); an https
        /// hop keeps the name, whose certificate a rebound private address cannot present. The body is streamed, at most 20 MB.
        /// </summary>
        public static async Task<Stream> DownloadAsync(Uri url, Func<IPAddress, bool> allowed, CancellationToken cancellationToken)
        {
            for (var hop = 0; ; hop++)
            {
                var address = await ResolveAsync(url, allowed, cancellationToken).ConfigureAwait(false);
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                if (url.Scheme == Uri.UriSchemeHttp && url.HostNameType == UriHostNameType.Dns)
                {
                    var host = address.AddressFamily == AddressFamily.InterNetworkV6 ? "[" + address + "]" : address.ToString();
                    request.RequestUri = new UriBuilder(url) { Host = host }.Uri;
                    request.Headers.Host = url.IsDefaultPort ? url.Host : url.Host + ":" + url.Port;
                }
                var response = await Downloads.Value.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
                var status = (int)response.StatusCode;
                if (status >= 300 && status < 400 && response.Headers.Location != null)
                {
                    var location = response.Headers.Location;
                    response.Dispose();
                    var next = location.IsAbsoluteUri ? location : new Uri(url, location);
                    if (hop >= MaxRedirects || (next.Scheme != Uri.UriSchemeHttp && next.Scheme != Uri.UriSchemeHttps))
                        throw new IOException(PompLanguage.Pick("첨부를 내려받지 못했어요: 리디렉션이 너무 많거나 올바르지 않아요.", "Could not download the attachment: too many or invalid redirects."));
                    url = next;
                    continue;
                }
                if (status < 200 || status >= 300)
                {
                    response.Dispose();
                    throw new IOException(PompLanguage.Pick("첨부를 내려받지 못했어요(HTTP " + status + ").", "Could not download the attachment (HTTP " + status + ")."));
                }
                if (response.Content.Headers.ContentLength > MaxFileBytes)
                {
                    response.Dispose();
                    throw TooLarge();
                }
                var body = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
                return new LimitedStream(body, MaxFileBytes, response);
            }
        }

        private static async Task<IPAddress> ResolveAsync(Uri url, Func<IPAddress, bool> allowed, CancellationToken cancellationToken)
        {
            IPAddress[] addresses;
            if (IPAddress.TryParse(url.IdnHost.Trim('[', ']'), out var literal))
            {
                addresses = new[] { literal };
            }
            else
            {
                try
                {
                    addresses = await Dns.GetHostAddressesAsync(url.IdnHost).ConfigureAwait(false);
                }
                catch (SocketException)
                {
                    throw new IOException(PompLanguage.Pick("첨부 주소의 호스트를 찾지 못했어요.", "Could not resolve the attachment's host."));
                }
                cancellationToken.ThrowIfCancellationRequested();
            }
            // Every address must pass: an https request picks one itself.
            if (addresses.Length == 0 || !addresses.All(allowed))
            {
                throw new IOException(PompLanguage.Pick(
                    "첨부 주소가 이 PC나 내부망을 가리켜서 내려받지 않았어요. 사내망 파일이면 연결의 \"사내망 파일 허용\"을 켜세요.",
                    "The attachment's address points at this PC or an internal network, so it was not downloaded. For files on a private network, turn on \"Private network files\" for the connector."));
            }
            // IPv4 first: a pinned plain-http request has no fallback, and IPv6 is the family more often unreachable.
            return addresses.OrderBy(address => address.AddressFamily == AddressFamily.InterNetwork ? 0 : 1).First();
        }

        private static IPAddress? EmbeddedIPv4(byte[] b)
        {
            bool Zero(int from, int to)
            {
                for (var i = from; i < to; i++)
                {
                    if (b[i] != 0) return false;
                }
                return true;
            }
            if (Zero(0, 10) && b[10] == 0xFF && b[11] == 0xFF) return new IPAddress(new[] { b[12], b[13], b[14], b[15] });            // ::ffff:a.b.c.d
            if (b[0] == 0x00 && b[1] == 0x64 && b[2] == 0xFF && b[3] == 0x9B && Zero(4, 12)) return new IPAddress(new[] { b[12], b[13], b[14], b[15] }); // 64:ff9b::/96
            if (b[0] == 0x20 && b[1] == 0x02) return new IPAddress(new[] { b[2], b[3], b[4], b[5] });                                  // 2002::/16 6to4
            if (Zero(0, 12) && !Zero(12, 16) && !(b[12] == 0 && b[13] == 0 && b[14] == 0 && b[15] == 1)) return new IPAddress(new[] { b[12], b[13], b[14], b[15] }); // ::a.b.c.d
            return null;
        }

        private static IOException TooLarge() =>
            new IOException(PompLanguage.Pick("첨부가 20 MB를 넘어요.", "The attachment is larger than 20 MB."));

        /// <summary>Reads through to a stream and fails once more than the limit came; disposes the owner (an HTTP response) with it.</summary>
        private sealed class LimitedStream : Stream
        {
            private readonly Stream _inner;
            private readonly long _limit;
            private readonly IDisposable? _owner;
            private long _read;

            public LimitedStream(Stream inner, long limit, IDisposable? owner = null)
            {
                _inner = inner;
                _limit = limit;
                _owner = owner;
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => _read; set => throw new NotSupportedException(); }

            public override int Read(byte[] buffer, int offset, int count) => Count(_inner.Read(buffer, offset, count));

            public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
                Count(await _inner.ReadAsync(buffer, offset, count, cancellationToken).ConfigureAwait(false));

            public override void Flush()
            {
            }

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    _inner.Dispose();
                    _owner?.Dispose();
                }
                base.Dispose(disposing);
            }

            private int Count(int read)
            {
                _read += read;
                if (_read > _limit) throw TooLarge();
                return read;
            }
        }
    }
}
