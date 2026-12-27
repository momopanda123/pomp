using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Pomp.Bridge;
using Pomp.Diagnostics;
using Pomp.Internal;

namespace Pomp.Features
{
    /// <summary>
    /// Runs a usage CLI hidden (no window, redirected output, never an interactive prompt): the process is started through
    /// the session's launcher, so a test can substitute it. The output is bounded in time and size; a process that exceeds either is
    /// ended. Failures are reported with fixed, credential-free texts; provider stderr is drained but never logged.
    /// </summary>
    internal static class OmpUsageRunner
    {
        internal const int MaxOutputBytes = 2 * 1024 * 1024;

        /// <returns>The complete standard output of a run that exited with code 0.</returns>
        /// <exception cref="ProviderSetupException">The run could not start, timed out, printed too much or failed.</exception>
        public static async Task<string> RunAsync(IOmpProcessLauncher launcher, OmpLaunchOptions launch, TimeSpan timeout, int maxOutputBytes, IPompLogger logger, CancellationToken cancellationToken)
        {
            IOmpProcess process;
            try { process = launcher.Start(launch); }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                logger.Warn("Usage CLI could not be started: " + ex.GetType().Name);
                throw new ProviderSetupException(SetupText.Get("사용량을 확인하지 못했습니다.", "Usage could not be checked."));
            }

            using (process)
            {
                var exited = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                EventHandler onExited = (sender, e) => exited.TrySetResult(true);
                process.Exited += onExited;
                try
                {
                    if (process.HasExited) exited.TrySetResult(true);
                    try { process.StandardInput.Dispose(); }
                    catch (Exception) { /* Nothing is written to it. */ }

                    var overflow = 0;
                    var stdout = ReadBoundedAsync(process.StandardOutput, maxOutputBytes, () =>
                    {
                        Interlocked.Exchange(ref overflow, 1);
                        Kill(process, logger);
                    });
                    var stderr = ReadBoundedAsync(process.StandardError, 0, null);
                    var all = Task.WhenAll(stdout, stderr, exited.Task);
                    using (var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                    {
                        limit.CancelAfter(timeout);
                        try { await all.WithCancellation(limit.Token).ConfigureAwait(false); }
                        catch (OperationCanceledException)
                        {
                            Kill(process, logger);
                            all.Observe();
                            if (cancellationToken.IsCancellationRequested) throw;
                            throw new ProviderSetupException(SetupText.Get(
                                "사용량 조회가 시간 초과되었습니다 ({0}초).",
                                "The usage lookup timed out ({0} s).",
                                timeout.TotalSeconds.ToString("0.#", CultureInfo.InvariantCulture)));
                        }
                    }

                    if (Volatile.Read(ref overflow) == 1)
                        throw new ProviderSetupException(SetupText.Get("사용량 데이터가 너무 많습니다.", "The usage data is too large."));
                    var code = process.ExitCode;
                    if (code.HasValue && code.Value != 0)
                    {
                        logger.Debug("Usage CLI exited with code " + code.Value.ToString(CultureInfo.InvariantCulture));
                        throw new ProviderSetupException(SetupText.Get("사용량 조회가 코드 {0}(으)로 끝났습니다.", "The usage lookup exited with code {0}.", code.Value.ToString(CultureInfo.InvariantCulture)));
                    }

                    return new UTF8Encoding(false).GetString(stdout.Result);
                }
                finally { process.Exited -= onExited; }
            }
        }

        private static void Kill(IOmpProcess process, IPompLogger logger)
        {
            try { process.Kill(); }
            catch (Exception ex) { logger.Debug("Killing usage CLI failed: " + ex.GetType().Name); }
        }

        /// <summary>Reads to the end of the stream keeping at most <paramref name="max"/> bytes; <paramref name="onOverflow"/> (when given) stops the read instead of discarding. Shared with <see cref="OmpLogoutRunner"/>.</summary>
        internal static async Task<byte[]> ReadBoundedAsync(Stream stream, int max, Action? onOverflow)
        {
            var buffer = new byte[8192];
            using (var memory = new MemoryStream())
            {
                while (true)
                {
                    int read;
                    try { read = await stream.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false); }
                    catch (Exception ex) when (ex is IOException || ex is ObjectDisposedException || ex is InvalidOperationException) { break; }
                    if (read == 0) break;
                    var room = max - (int)memory.Length;
                    if (read > room)
                    {
                        if (onOverflow != null)
                        {
                            onOverflow();
                            break;
                        }

                        // Keep draining so the process never blocks on a full pipe.
                        if (room > 0) memory.Write(buffer, 0, room);
                        continue;
                    }

                    memory.Write(buffer, 0, read);
                }

                return memory.ToArray();
            }
        }
    }

    /// <summary>
    /// Turns <c>omp usage --json</c> output (<c>{ generatedAt, reports: [...], accountsWithoutUsage, disabledCredentials, capacity }</c>) into the
    /// <c>usage</c> object of <c>setup/state</c>. Everything is parsed defensively: malformed entries are dropped, sizes are capped
    /// (64 reports, 32 limits each, 200 characters per string, no control characters, about 256 KiB in total) and times become ISO 8601 UTC.
    /// </summary>
    internal static class OmpUsageReader
    {
        internal const int MaxReports = 64;
        internal const int MaxLimits = 32;
        private const int MaxText = 200;
        private const int MaxResultChars = 256 * 1024;
        private static readonly string[] Statuses = { "ok", "warning", "exhausted", "unknown" };

        /// <exception cref="ProviderSetupException">The text is not usage output at all.</exception>
        public static JObject Parse(string? text, DateTimeOffset now)
        {
            var root = ReadRoot(text);
            if (root == null || !(root["reports"] is JArray reports))
                throw new ProviderSetupException(SetupText.Get("사용량 데이터가 올바르지 않습니다.", "The usage data is invalid."));
            var result = new JArray();
            var unreported = new JArray();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            HashSet<string>? reauth = null;
            var size = 0;
            void WithoutQuota(JObject account)
            {
                var id = account.GetString("provider");
                if (id == null || !SetupSanitize.IsProviderId(id) || AcpCatalog.IsReserved(id) || size + id.Length + 3 > MaxResultChars) return;
                if (seen.Count < 128 && seen.Add(id))
                {
                    unreported.Add(id);
                    size += id.Length + 3;
                }

                // The CLI records 401/403 per credential. Expose only the provider, never the identity or error body.
                if (account.GetString("type") != "oauth" || account.GetDouble("usageAuthRejected") is not (401 or 403)
                    || !seen.Contains(id) || size + id.Length + 3 > MaxResultChars) return;
                reauth ??= new HashSet<string>(StringComparer.Ordinal);
                if (reauth.Add(id)) size += id.Length + 3;
            }

            if (root["accountsWithoutUsage"] is JArray accounts)
                foreach (var account in accounts.OfType<JObject>()) WithoutQuota(account);
            foreach (var item in reports.OfType<JObject>())
            {
                if (!(item["limits"] is JArray nativeLimits)) continue;
                var report = nativeLimits.Count == 0 ? null : ParseReport(item, nativeLimits);
                if (report == null)
                {
                    // Some accounts have no windows; others send only empty placeholders.
                    WithoutQuota(item);
                    continue;
                }
                var length = report.ToString(Formatting.None).Length;
                if (size + length > MaxResultChars) break;
                size += length;
                result.Add(report);
                if (result.Count == MaxReports) break;
            }

            var usage = new JObject { ["fetchedAt"] = Time(root["generatedAt"]) ?? Iso(now), ["reports"] = result, ["unreportedProviders"] = unreported };
            if (reauth != null) usage["reauthProviders"] = new JArray(reauth);
            return usage;
        }

        // agy emits a command envelope. The outer "usage" counts tokens for that command, not subscription quota.
        // One pool is shared across all models in a group; never multiply it by the number of model variants.
        internal static JObject? ParseAcpReport(string text, DateTimeOffset now)
        {
            var root = ReadRoot(text);
            var command = root.GetObject("command");
            if (root.GetString("status") != "SUCCESS" || command.GetString("name") != "usage" ||
                command.GetObject("data").GetArray("groups") is not JArray groups) return null;

            var limits = new JArray();
            foreach (var group in groups.OfType<JObject>())
            {
                if (group["buckets"] is not JArray buckets) continue;
                var name = SetupSanitize.Line(group.GetString("name"), 80);
                foreach (var bucket in buckets.OfType<JObject>())
                {
                    var window = SetupSanitize.Line(bucket.GetString("window"), 32);
                    var remaining = Finite(bucket, "remaining_fraction");
                    if (window == null || remaining == null || remaining < 0 || remaining > 1) continue;
                    var id = bucket.GetString("id");
                    var tier = id?.StartsWith("gemini-", StringComparison.Ordinal) == true ? "acp-gemini"
                        : id?.StartsWith("3p-", StringComparison.Ordinal) == true ? "acp-3p" : null;
                    var limit = new JObject
                    {
                        ["label"] = tier != null ? window : name ?? window, ["window"] = window,
                        ["usedFraction"] = 1 - remaining.Value, ["status"] = "unknown",
                    };
                    if (tier != null) limit["tier"] = tier;
                    if (Time(bucket["reset_time"]) is string reset) limit["resetsAt"] = reset;
                    limits.Add(limit);
                    if (limits.Count == MaxLimits) break;
                }
                if (limits.Count == MaxLimits) break;
            }
            return limits.Count == 0 ? null : new JObject
            {
                ["provider"] = AcpCatalog.Provider, ["fetchedAt"] = Iso(now), ["limits"] = limits,
            };
        }

        /// <summary>The usage of the accounts omp keeps on this PC, and what the <paramref name="previous"/> run knew of every other provider.</summary>
        public static JObject WithLocal(JObject? previous, JObject local)
        {
            if (previous == null) return local;
            const string reports = "reports";
            string[] lists = { "unreportedProviders", "reauthProviders" };
            string? Provider(JToken row) => row is JObject report ? report.GetString("provider") : (string?)row;
            var known = new HashSet<string?>(lists.Append(reports).SelectMany(name => local[name] as JArray ?? new JArray()).Select(Provider), StringComparer.Ordinal);
            var result = (JObject)local.DeepClone();
            foreach (var name in lists.Append(reports))
            {
                var others = (previous[name] as JArray ?? new JArray()).Where(row => !known.Contains(Provider(row))).ToArray();
                if (others.Length == 0) continue;
                if (result[name] is not JArray rows) result[name] = rows = new JArray();
                foreach (var row in others) rows.Add(row.DeepClone());
            }
            return result;
        }

        /// <summary>The previous usage (or an empty one) carrying the reason the latest run failed.</summary>
        public static JObject WithError(JObject? previous, string error, DateTimeOffset now)
        {
            var result = previous != null ? (JObject)previous.DeepClone() : new JObject { ["fetchedAt"] = Iso(now), ["reports"] = new JArray() };
            result["error"] = string.IsNullOrEmpty(error) ? SetupText.Get("사용량을 불러오지 못했습니다.", "Usage could not be loaded.") : error;
            return result;
        }

        private static JObject? ReadRoot(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            var start = text!.IndexOf('{');
            if (start < 0) return null;
            try
            {
                using (var reader = new JsonTextReader(new StringReader(text.Substring(start)))
                {
                    MaxDepth = 16, DateParseHandling = DateParseHandling.None, FloatParseHandling = FloatParseHandling.Double,
                })
                {
                    return JObject.Load(reader);
                }
            }
            catch (JsonException) { return null; }
        }

        private static JObject? ParseReport(JObject report, JArray nativeLimits)
        {
            var provider = SetupSanitize.Line(report.GetString("provider"), MaxText);
            if (provider == null || AcpCatalog.IsReserved(provider)) return null;
            var limits = new JArray();
            foreach (var item in nativeLimits.OfType<JObject>())
            {
                var limit = ParseLimit(item);
                if (limit != null) limits.Add(limit);
                if (limits.Count == MaxLimits) break;
            }

            if (limits.Count == 0) return null;
            var result = new JObject { ["provider"] = provider };
            // A cached observation can precede the CLI snapshot, or already carry an elapsed reset.
            var fetchedAt = Time(report["fetchedAt"]);
            if (fetchedAt != null) result["fetchedAt"] = fetchedAt;
            var account = AccountLabel(report);
            if (account != null) result["account"] = account;
            // The subscription plan when the provider names it (Codex: metadata.planType, e.g. "prolite", "plus", "pro").
            var metadata = report["metadata"] as JObject;
            var org = SetupSanitize.Line(metadata?.GetString("orgName"), MaxText)
                ?? SetupSanitize.Line(metadata?.GetString("orgId"), MaxText);
            if (org != null && !string.Equals(org, account, StringComparison.Ordinal)) result["org"] = org;
            var accountId = Label(metadata?["accountId"], true) ?? Label(report["accountId"], true) ?? ScopedAccountId(report);
            if (accountId != null && !string.Equals(accountId, account, StringComparison.Ordinal)) result["accountId"] = accountId;
            if (SafePositiveId(metadata?["credentialId"]) is long credentialId) result["credentialId"] = credentialId;
            if (metadata?["credentialIds"] is JArray rawIds)
            {
                var ids = new JArray();
                foreach (var token in rawIds)
                {
                    if (SafePositiveId(token) is long id && !ids.Any(existing => (long)existing == id)) ids.Add(id);
                    if (ids.Count == 16) break;
                }
                if (ids.Count > 0) result["credentialIds"] = ids;
            }
            var plan = SetupSanitize.Line(metadata?.GetString("subscriptionPlan"), 40)
                ?? SetupSanitize.Line(metadata?.GetString("planType") ?? metadata?.GetString("plan") ?? metadata?.GetString("subscriptionType"), 40);
            if (plan != null) result["plan"] = plan;
            result["limits"] = limits;
            return result;
        }

        private static JObject? ParseLimit(JObject limit)
        {
            var window = limit["window"] as JObject;
            // Stale or brokered reports may label an empty window "1 hour". A missing duration
            // (calendar periods, balances, model allowances) is different from an explicit zero.
            if (window.GetDouble("durationMs") <= 0) return null;
            var label = SetupSanitize.Line(limit.GetString("label"), MaxText) ?? SetupSanitize.Line(limit.GetString("id"), MaxText);
            if (label == null) return null;
            // Retry-after refusal reports encode blocked/unblocked as 1/0; neither is a quota observation.
            var retryAfter = window?.GetString("id") == "retry-after";
            var amount = retryAfter ? null : limit["amount"] as JObject;
            var windowLabel = window != null
                ? SetupSanitize.Line(window.GetString("label") ?? window.GetString("id"), MaxText)
                : limit["window"]?.Type == JTokenType.String ? SetupSanitize.Line((string?)limit["window"], MaxText) : null;
            var resetsAt = Time(window?["resetsAt"] ?? window?["resetAt"]) ?? Time(limit["resetsAt"]);
            var used = NonNegative(amount, "used");
            var max = NonNegative(amount, "limit");
            var unit = SetupSanitize.Token(amount?.GetString("unit"));
            var remaining = unit == "credits" || unit == "usd" ? Finite(amount, "remaining") : NonNegative(amount, "remaining");
            var usedFraction = Fraction(amount, "usedFraction");
            if (usedFraction == null)
            {
                if (used != null && max > 0) usedFraction = Math.Min(1, used.Value / max.Value);
                else if (unit == "percent" && used != null) usedFraction = Math.Min(1, used.Value / 100);
                else if (Fraction(amount, "remainingFraction") is double fraction) usedFraction = 1 - fraction;
            }

            var unlimited = limit["notes"] is JArray notes && notes.Any(note => note.Type == JTokenType.String && (string?)note == "Unlimited");
            var statusText = limit.GetString("status");
            var status = Statuses.Contains(statusText) ? statusText : null;
            // A label alone says nothing.
            if (usedFraction == null && used == null && remaining == null && max == null && resetsAt == null && status == null && !unlimited) return null;
            var result = new JObject { ["label"] = label };
            if (retryAfter) result["retryAfter"] = true;
            if (windowLabel != null) result["window"] = windowLabel;
            if (resetsAt != null) result["resetsAt"] = resetsAt;
            var resetLabel = SetupSanitize.Line(window?.GetString("resetLabel"), 32);
            if (resetsAt != null && resetLabel != null) result["resetLabel"] = resetLabel;
            if (unlimited) result["unlimited"] = true;
            if (remaining != null) result["remaining"] = remaining.Value;
            if (usedFraction != null) result["usedFraction"] = usedFraction.Value;
            if (used != null) result["used"] = used.Value;
            if (max != null) result["limit"] = max.Value;
            if (unit != null) result["unit"] = unit;
            result["status"] = status ?? "unknown";
            // Which models the limit counts: shared by all of the account's models, or one model family ("tier": opus, fable,
            // spark...) / one model id. The page shows the shared limits and the current model's own.
            if (limit["scope"] is JObject scope)
            {
                if (scope["shared"]?.Type == JTokenType.Boolean) result["shared"] = (bool)scope["shared"]!;
                var tier = SetupSanitize.Token(scope.GetString("tier")?.ToLowerInvariant());
                if (tier != null) result["tier"] = tier;
                var modelId = SetupSanitize.Line(scope.GetString("modelId"), MaxText);
                if (modelId != null) result["modelId"] = modelId;
            }

            return result;
        }

        private static double? Finite(JObject? source, string name)
        {
            var value = source.GetDouble(name);
            return value.HasValue && !double.IsNaN(value.Value) && !double.IsInfinity(value.Value) ? value : null;
        }

        private static double? NonNegative(JObject? source, string name)
        {
            var value = Finite(source, name);
            return value >= 0 ? value : null;
        }

        private static double? Fraction(JObject? source, string name)
        {
            var value = Finite(source, name);
            return value.HasValue ? Math.Max(0, Math.Min(1, value.Value)) : (double?)null;
        }

        private static string? ScopedAccountId(JObject report)
        {
            foreach (var limit in (report["limits"] as JArray ?? new JArray()).OfType<JObject>())
            {
                var label = Label((limit["scope"] as JObject)?["accountId"], true);
                if (label != null) return label;
            }
            return null;
        }

        internal static long? SafePositiveId(JToken? token)
        {
            if (token is not JValue value || token.Type != JTokenType.Integer) return null;
            long id;
            if (value.Value is long l) id = l;
            else if (value.Value is int i) id = i;
            else return null;
            return id >= 1 && id <= 9007199254740991L ? id : (long?)null;
        }

        /// <summary>The label of the account a report belongs to: an e-mail address first, then whatever account name or id omp reports.</summary>
        private static string? AccountLabel(JObject report)
        {
            var metadata = report["metadata"] as JObject;
            // An e-mail address is text; the other labels may be numeric ids.
            var label = Label(metadata?["email"], false) ?? Label(report["email"], false) ?? Label(report["account"], true) ?? Label(metadata?["account"], true)
                ?? Label(metadata?["username"], false) ?? Label(metadata?["accountId"], true) ?? Label(report["accountId"], true) ?? Label(metadata?["userId"], true);
            if (label != null) return label;
            return ScopedAccountId(report);
        }

        private static string? Label(JToken? token, bool allowNumber)
        {
            if (token == null) return null;
            switch (token.Type)
            {
                case JTokenType.String: return SetupSanitize.Line((string?)token, MaxText);
                case JTokenType.Integer: return allowNumber ? SetupSanitize.Line(token.ToString(Formatting.None), MaxText) : null;
                case JTokenType.Object:
                    var obj = (JObject)token;
                    return Label(obj["email"], false) ?? Label(obj["name"], false) ?? Label(obj["id"], true) ?? Label(obj["accountId"], true);
                default: return null;
            }
        }

        /// <summary>An epoch time in milliseconds (or seconds), a numeric string or an ISO 8601 string as ISO 8601 UTC; null when it is none of these.</summary>
        internal static string? Time(JToken? token)
        {
            if (token == null) return null;
            DateTimeOffset value;
            switch (token.Type)
            {
                case JTokenType.Integer:
                case JTokenType.Float:
                    if (!FromEpoch((double)token, out value)) return null;
                    break;
                case JTokenType.String:
                    var text = ((string?)token)?.Trim();
                    if (string.IsNullOrEmpty(text) || text!.Length > 40) return null;
                    if (text.All(c => c >= '0' && c <= '9'))
                    {
                        if (!double.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || !FromEpoch(number, out value)) return null;
                    }
                    else if (!DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out value)) return null;
                    break;
                default:
                    return null;
            }

            return value.Year < 2000 || value.Year > 2200 ? null : Iso(value);
        }

        private static bool FromEpoch(double number, out DateTimeOffset value)
        {
            value = default;
            if (double.IsNaN(number) || double.IsInfinity(number) || number < 0) return false;
            // Seconds for anything before 1973 read as milliseconds.
            var milliseconds = number < 1e11 ? number * 1000 : number;
            if (milliseconds > 253402300799999d) return false;
            value = DateTimeOffset.FromUnixTimeMilliseconds((long)milliseconds);
            return true;
        }

        private static string Iso(DateTimeOffset value) => value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
    }
}
