using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Pomp.Adapters;
using Pomp.Diagnostics;
using Pomp.Internal;

namespace Pomp.Features
{
    /// <summary>
    /// Model servers the user runs themselves (a name, its address, an optional key, the API format the server speaks), saved next to
    /// the API keys in <c>credentials\local-models.json</c> with the key encrypted like the API keys. The engine gets them as
    /// <c>POMP_LOCAL_MODELS</c>; the POMP extension (<c>extensions/local-models.ts</c>) registers each as a provider whose models are
    /// the server's model list.
    /// </summary>
    internal sealed partial class ProviderCredentialStore
    {
        private const int MaxLocalFileBytes = 256 * 1024;
        /// <summary>The servers travel to omp in one environment variable (Windows allows 32,767 characters).</summary>
        internal const int MaxLocalLaunchChars = 30000;
        private static readonly Regex LocalServerId = new Regex("^local-[a-z0-9-]{1,40}$", RegexOptions.CultureInvariant);
        private static readonly Regex CertificatePem = new Regex("\\A-----BEGIN CERTIFICATE-----\\r?\\n([A-Za-z0-9+/=\\r\\n]+?)\\r?\\n?-----END CERTIFICATE-----\\r?\\n?\\z", RegexOptions.CultureInvariant);
        /// <summary>
        /// The API formats a server can be saved with, as omp's own ids (the extension's <c>LOCAL_APIS</c>): OpenAI Chat Completions, which
        /// a server saved without a format speaks, OpenAI Responses and Anthropic Messages.
        /// </summary>
        internal static readonly string[] LocalServerApis = { "openai-completions", "openai-responses", "anthropic-messages" };

        private string LocalFile => Path.Combine(Path.GetDirectoryName(_file)!, "local-models.json");

        /// <summary>
        /// Adds a server, or replaces the one with <paramref name="id"/>. An empty key keeps that server's saved key, an empty format its
        /// format (a new server then speaks the first of <see cref="LocalServerApis"/>).
        /// </summary>
        public string SaveLocalServer(string? id, string? name, string? address, string? key, string? api = null) =>
            SaveLocalServer(id, name, address, key, api, out _);

        public string SaveLocalServer(string? id, string? name, string? address, string? key, string? api, out bool isShared)
        {
            isShared = false;
            name = name?.Trim();
            address = address?.Trim();
            if (string.IsNullOrEmpty(key)) key = null;
            if (string.IsNullOrEmpty(api)) api = null;
            ValidateServerName(name);
            ValidateAddress(address);
            if (key != null) ValidateKey(key);
            if (api != null && Array.IndexOf(LocalServerApis, api) < 0)
                throw new ProviderSetupException(SetupText.Get("API 형식이 올바르지 않습니다.", "The API format is invalid."));
            lock (_lock)
            {
                try
                {
                    var servers = ReadLocalServers(forWrite: true);
                    JObject? entry = null;
                    if (!string.IsNullOrEmpty(id))
                    {
                        entry = servers.OfType<JObject>().FirstOrDefault(server => (string?)server["id"] == id)
                            ?? throw new ProviderSetupException(SetupText.Get("그 로컬 서버를 찾을 수 없습니다.", "That local server was not found."));
                    }
                    if (servers.OfType<JObject>().Any(server => server != entry && string.Equals((string?)server["name"], name, StringComparison.OrdinalIgnoreCase)))
                        throw new ProviderSetupException(SetupText.Get("같은 이름의 로컬 서버가 이미 있습니다.", "A local server with this name already exists."));
                    if (entry == null)
                    {
                        entry = new JObject { ["id"] = NewServerId(name!, servers) };
                        servers.Add(entry);
                    }

                    entry["name"] = name;
                    entry["address"] = address;
                    if (api != null)
                    {
                        // Another PC's share is omp's gateway, which speaks Chat Completions only.
                        if (entry["certificate"] != null && api != LocalServerApis[0])
                            throw new ProviderSetupException(SetupText.Get("다른 PC가 공유한 서버의 API 형식은 바꿀 수 없습니다.", "The API format of a server another PC shares cannot be changed."));
                        // The default is stored as no field at all, like every server saved before there were formats.
                        if (api == LocalServerApis[0]) entry.Remove("api"); else entry["api"] = api;
                    }
                    entry["savedUtc"] = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
                    if (key != null)
                    {
                        var bytes = Encoding.UTF8.GetBytes(key);
                        try { entry["key"] = Convert.ToBase64String(Dpapi.Transform(bytes, false, KeyPurpose)); }
                        finally { Array.Clear(bytes, 0, bytes.Length); }
                    }

                    if (LaunchValue(servers).Length > MaxLocalLaunchChars)
                        throw new ProviderSetupException(SetupText.Get("로컬 서버 목록이 너무 커서 더 저장할 수 없습니다.", "The local server list is too large to save more."));
                    WriteLocalServers(servers);
                    isShared = entry["certificate"] != null;
                    return (string)entry["id"]!;
                }
                catch (ProviderSetupException) { throw; }
                catch (Exception)
                {
                    // Never retain an exception whose text could contain credential material.
                    throw new ProviderSetupException(SetupText.Get("로컬 서버를 저장하지 못했습니다.", "The local server could not be saved."));
                }
            }
        }

        /// <summary>
        /// Saves the server another PC shares (docs: model sharing): the server whose address is <paramref name="address"/> gets the new key
        /// and pinned certificate, else a new one named after the sharing PC (made unique) is added. Returns the server's name.
        /// </summary>
        public string SaveSharedServer(string? sharingName, string address, string key, string certificatePem)
        {
            ValidateAddress(address);
            ValidateKey(key);
            if (!ValidCertificatePem(certificatePem))
                throw new ProviderSetupException(SetupText.Get("공유 PC의 인증서가 올바르지 않습니다.", "The sharing PC's certificate is invalid."));
            // The sharing PC's own name, shown only after sanitizing (one line, at most 40 characters).
            var baseName = SetupSanitize.Line(sharingName, 40) ?? SetupText.Get("다른 PC", "Shared PC");
            lock (_lock)
            {
                try
                {
                    var servers = ReadLocalServers(forWrite: true);
                    var entry = servers.OfType<JObject>().FirstOrDefault(server => string.Equals((string?)server["address"], address, StringComparison.OrdinalIgnoreCase));
                    if (entry == null)
                    {
                        var name = UniqueServerName(baseName, servers);
                        entry = new JObject { ["id"] = NewServerId(name, servers), ["name"] = name, ["address"] = address };
                        servers.Add(entry);
                    }

                    entry["savedUtc"] = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
                    entry["certificate"] = certificatePem;
                    var bytes = Encoding.UTF8.GetBytes(key);
                    try { entry["key"] = Convert.ToBase64String(Dpapi.Transform(bytes, false, KeyPurpose)); }
                    finally { Array.Clear(bytes, 0, bytes.Length); }

                    if (LaunchValue(servers).Length > MaxLocalLaunchChars)
                        throw new ProviderSetupException(SetupText.Get("로컬 서버 목록이 너무 커서 더 저장할 수 없습니다.", "The local server list is too large to save more."));
                    WriteLocalServers(servers);
                    return (string)entry["name"]!;
                }
                catch (ProviderSetupException) { throw; }
                catch (Exception)
                {
                    // Never retain an exception whose text could contain credential material.
                    throw new ProviderSetupException(SetupText.Get("공유 모델 서버를 저장하지 못했습니다.", "The shared model server could not be saved."));
                }
            }
        }

        public void RemoveLocalServer(string? id) => RemoveLocalServer(id, out _);

        public void RemoveLocalServer(string? id, out bool isShared)
        {
            isShared = false;
            lock (_lock)
            {
                try
                {
                    var servers = ReadLocalServers(forWrite: true);
                    var entry = servers.OfType<JObject>().FirstOrDefault(server => (string?)server["id"] == id)
                        ?? throw new ProviderSetupException(SetupText.Get("그 로컬 서버를 찾을 수 없습니다.", "That local server was not found."));
                    var shared = entry["certificate"] != null;
                    servers.Remove(entry);
                    WriteLocalServers(servers);
                    isShared = shared;
                }
                catch (ProviderSetupException) { throw; }
                catch (Exception)
                {
                    throw new ProviderSetupException(SetupText.Get("로컬 서버를 삭제하지 못했습니다.", "The local server could not be removed."));
                }
            }
        }

        // Match the extension's parseServers normalization. The journal never contains an address or a key.
        internal static string ServerHash(string address, string api) => ContentHash.Compute(address.TrimEnd('/') + "\n" + api);

        internal string? KnowledgeServerHash(string provider)
        {
            if (!LocalServerId.IsMatch(provider)) return null;
            lock (_lock)
            {
                var server = ReadLocalServers().OfType<JObject>().FirstOrDefault(s => (string?)s["id"] == provider);
                return server == null ? null : ServerHash((string)server["address"]!, (string?)server["api"] ?? LocalServerApis[0]);
            }
        }

        /// <summary>The saved servers for the page: id, name, address, whether a key is saved, when. Never the key.</summary>
        public JArray LocalServers()
        {
            lock (_lock)
            {
                return new JArray(ReadLocalServers().OfType<JObject>().Select(server =>
                {
                    var row = new JObject
                    {
                        ["id"] = server["id"]!.DeepClone(), ["name"] = server["name"]!.DeepClone(), ["address"] = server["address"]!.DeepClone(),
                        ["api"] = (string?)server["api"] ?? LocalServerApis[0],
                        ["hasKey"] = server["key"] != null, ["savedUtc"] = server["savedUtc"]!.DeepClone(),
                    };
                    // Saved from another PC's model sharing (a pinned certificate): the page marks it.
                    if (server["certificate"] != null) row["shared"] = true;
                    return row;
                }));
            }
        }

        /// <summary>The certificates pinned for shared servers, concatenated as one PEM bundle (null when no server has one).</summary>
        public string? LocalServersCertificateBundle()
        {
            lock (_lock)
            {
                var pems = ReadLocalServers().OfType<JObject>().Select(server => (string?)server["certificate"]).Where(pem => pem != null)
                    .Select(pem => pem!.Replace("\r\n", "\n").TrimEnd('\n') + "\n").Distinct(StringComparer.Ordinal).ToList();
                return pems.Count == 0 ? null : string.Concat(pems);
            }
        }

        /// <summary>
        /// For an omp launch: writes the pinned certificates to <c>credentials\local-models-ca.pem</c> and points <c>NODE_EXTRA_CA_CERTS</c>
        /// at it, so only the omp processes POMP starts trust the shared servers. Without pinned certificates nothing is set (never throws).
        /// </summary>
        public void ApplyLocalServersCertificates(System.Collections.Generic.IDictionary<string, string> environment)
        {
            var bundle = LocalServersCertificateBundle();
            if (bundle == null) return;
            var file = Path.Combine(Path.GetDirectoryName(_file)!, "local-models-ca.pem");
            try
            {
                lock (_lock) AtomicFile.WriteAllText(file, bundle);
                environment["NODE_EXTRA_CA_CERTS"] = file;
            }
            catch (Exception ex)
            {
                _logger.Warn("The shared model server certificates could not be written for the omp launch: " + ex.GetType().Name);
            }
        }

        /// <summary>The value of <c>POMP_LOCAL_MODELS</c>: <c>[{ id, name, address, key?, api?, shared? }]</c> as JSON, or null without servers.</summary>
        public string? LocalServersLaunchValue()
        {
            lock (_lock)
            {
                var servers = ReadLocalServers();
                if (servers.Count == 0) return null;
                var value = LaunchValue(servers);
                if (value.Length <= MaxLocalLaunchChars) return value;
                _logger.Warn("The local model servers do not fit the omp launch environment; none were passed.");
                return null;
            }
        }

        /// <summary>
        /// Non-shared local model servers for live sync into a running engine (<c>[]</c> when none remain).
        /// Shared servers carry pinned CA certificates loaded via <c>NODE_EXTRA_CA_CERTS</c> at startup and stay managed by engine launch.
        /// </summary>
        public string? NonSharedLocalServersSyncValue()
        {
            lock (_lock)
            {
                // A read failure must not masquerade as the intentional removal of every server.
                var nonShared = new JArray(ReadLocalServers(forWrite: true).OfType<JObject>().Where(server => server["certificate"] == null));
                var value = LaunchValue(nonShared);
                if (value.Length <= MaxLocalLaunchChars) return value;
                _logger.Warn("The non-shared local model servers exceed the live sync payload limit.");
                return null;
            }
        }

        private string LaunchValue(JArray servers)
        {
            var rows = new JArray();
            foreach (var server in servers.OfType<JObject>())
            {
                var row = new JObject { ["id"] = server["id"]!.DeepClone(), ["name"] = server["name"]!.DeepClone(), ["address"] = server["address"]!.DeepClone() };
                if (server["api"] != null) row["api"] = server["api"]!.DeepClone();
                if (server["certificate"] != null) row["shared"] = true;
                if (server["key"] is JValue encrypted && encrypted.Type == JTokenType.String)
                {
                    try
                    {
                        var bytes = Dpapi.Transform(Convert.FromBase64String((string)encrypted!), true, KeyPurpose);
                        try
                        {
                            var key = new UTF8Encoding(false, true).GetString(bytes);
                            ValidateKey(key);
                            row["key"] = key;
                        }
                        finally { Array.Clear(bytes, 0, bytes.Length); }
                    }
                    catch (Exception)
                    {
                        _logger.Warn("A saved local server key could not be decrypted; the server is passed without it.");
                    }
                }
                rows.Add(row);
            }
            return rows.ToString(Formatting.None);
        }

        private static string NewServerId(string name, JArray servers)
        {
            var slug = Regex.Replace(name.ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
            if (slug.Length > 30) slug = slug.Substring(0, 30).TrimEnd('-');
            if (slug.Length == 0) slug = "server";
            var taken = servers.OfType<JObject>().Select(server => (string?)server["id"]).ToList();
            var id = "local-" + slug;
            for (var n = 2; taken.Contains(id); n++) id = "local-" + slug + "-" + n.ToString(CultureInfo.InvariantCulture);
            return id;
        }

        /// <summary><paramref name="name"/>, or with <c>-2</c>, <c>-3</c>... when a server already has it (at most 40 characters).</summary>
        private static string UniqueServerName(string name, JArray servers)
        {
            var taken = new System.Collections.Generic.HashSet<string>(servers.OfType<JObject>().Select(server => (string?)server["name"] ?? string.Empty), StringComparer.OrdinalIgnoreCase);
            var candidate = name;
            for (var n = 2; taken.Contains(candidate); n++)
            {
                var suffix = "-" + n.ToString(CultureInfo.InvariantCulture);
                candidate = (name.Length + suffix.Length > 40 ? name.Substring(0, 40 - suffix.Length).TrimEnd() : name) + suffix;
            }

            return candidate;
        }

        /// <summary>Exactly one PEM <c>CERTIFICATE</c> block of at most 8 KB whose body is a DER sequence.</summary>
        internal static bool ValidCertificatePem(string? pem)
        {
            if (pem == null || pem.Length > 8192) return false;
            var match = CertificatePem.Match(pem);
            if (!match.Success) return false;
            try
            {
                var der = Convert.FromBase64String(Regex.Replace(match.Groups[1].Value, "\\s+", string.Empty));
                return der.Length > 0 && der[0] == 0x30;
            }
            catch (FormatException) { return false; }
        }

        private static void ValidateServerName(string? name)
        {
            if (string.IsNullOrEmpty(name) || name!.Length > 40 || name.Any(char.IsControl))
                throw new ProviderSetupException(SetupText.Get("로컬 서버 이름이 올바르지 않습니다.", "The local server name is invalid."));
        }

        /// <summary>An absolute http(s) address without user information, spaces or control characters.</summary>
        internal static void ValidateAddress(string? address)
        {
            if (address == null || address.Length > 2048 || address.Any(c => char.IsWhiteSpace(c) || char.IsControl(c))
                || !Uri.TryCreate(address, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
                || uri.UserInfo.Length > 0 || string.IsNullOrEmpty(uri.Host))
                throw new ProviderSetupException(SetupText.Get("주소 형식이 올바르지 않습니다.", "The address is invalid."));
        }

        private JArray ReadLocalServers(bool forWrite = false)
        {
            try
            {
                var data = StoreJson.Read(LocalFile, MaxLocalFileBytes, 6, FileShare.Read | FileShare.Delete);
                if (data == null) return new JArray();
                if (data["servers"] is not JArray servers)
                    throw new InvalidDataException();
                var ids = new System.Collections.Generic.HashSet<string>(StringComparer.Ordinal);
                foreach (var token in servers)
                {
                    if (!(token is JObject server) || server["id"]?.Type != JTokenType.String || !LocalServerId.IsMatch((string)server["id"]!) || !ids.Add((string)server["id"]!)
                        || server["name"]?.Type != JTokenType.String || server["address"]?.Type != JTokenType.String || server["savedUtc"]?.Type != JTokenType.String
                        || (server["key"] != null && (server["key"]!.Type != JTokenType.String || ((string)server["key"]!).Length > 32768))
                        || (server["api"] != null && (server["api"]!.Type != JTokenType.String || Array.IndexOf(LocalServerApis, (string)server["api"]!) < 0))
                        || (server["certificate"] != null && (server["certificate"]!.Type != JTokenType.String || !ValidCertificatePem((string)server["certificate"]!))))
                        throw new InvalidDataException();
                    ValidateServerName((string)server["name"]!);
                    ValidateAddress((string)server["address"]!);
                    if (server["key"] != null) Convert.FromBase64String((string)server["key"]!);
                }
                data["servers"] = null;
                return servers;
            }
            catch (Exception ex) when (LocalStoreJson.IsReadFailure(ex) || ex is ProviderSetupException)
            {
                _logger.Warn("The local model server file could not be read.");
                if (forWrite) throw new ProviderSetupException(SetupText.Get("로컬 서버 파일을 읽을 수 없습니다.", "The local model server file could not be read."));
                return new JArray();
            }
        }

        private void WriteLocalServers(JArray servers)
        {
            var text = new JObject { ["servers"] = servers }.ToString(Formatting.None);
            if (Encoding.UTF8.GetByteCount(text) > MaxLocalFileBytes)
                throw new ProviderSetupException(SetupText.Get("로컬 서버 목록이 너무 커서 더 저장할 수 없습니다.", "The local server list is too large to save more."));
            AtomicFile.WriteAllText(LocalFile, text);
        }
    }
}
