using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Pomp.Diagnostics;
using Pomp.Internal;

namespace Pomp.Features.ModelShare
{
    /// <summary>
    /// What omp knows but its gateway's <c>/v1/models</c> does not say: the thinking efforts of each model it serves. They come from the same
    /// gateway's <c>/v1/pi/models</c>. That list leaves out the levels of a model without reviewed thinking metadata, although omp offers them
    /// to its own user: those are read from this PC's <c>omp models ls --json</c>. POMP never makes levels up, so a model neither names has none.
    /// A failed read keeps the efforts known before.
    /// </summary>
    internal sealed class ModelShareEfforts
    {
        // The gateway takes over a changed sign-in, and with it other models, within 10 s (omp's CREDENTIAL_SYNC_INTERVAL_MS).
        private static readonly TimeSpan CacheTime = TimeSpan.FromSeconds(10);
        // The own list costs an omp start: at most one a minute, and only for models it was not asked about yet.
        private static readonly TimeSpan OwnListInterval = TimeSpan.FromMinutes(1);

        private readonly Func<Task<string?>> _gatewayList;
        private readonly Func<Task<string?>> _ownList;
        private readonly Func<DateTime> _clock;
        private readonly IPompLogger _logger;
        private readonly SemaphoreSlim _reading = new SemaphoreSlim(1, 1);
        private DateTime _readUtc;
        private volatile IReadOnlyDictionary<string, IReadOnlyList<string>?> _served = new Dictionary<string, IReadOnlyList<string>?>();

        // Only touched by the one ReadOwnAsync that holds _ownGate, except for the published _own.
        private readonly SemaphoreSlim _ownGate = new SemaphoreSlim(1, 1);
        private DateTime _nextOwnUtc;
        private HashSet<string> _asked = new HashSet<string>(StringComparer.Ordinal);
        private volatile IReadOnlyDictionary<string, IReadOnlyList<string>?> _own = new Dictionary<string, IReadOnlyList<string>?>();

        /// <param name="gatewayList">Reads the gateway's <c>/v1/pi/models</c> in bounded time; null when it does not answer with one.</param>
        /// <param name="ownList">Runs <c>omp models ls --json</c> in bounded time; null when it fails.</param>
        /// <param name="clock">UTC now (tests).</param>
        public ModelShareEfforts(Func<Task<string?>> gatewayList, Func<Task<string?>> ownList, IPompLogger logger, Func<DateTime>? clock = null)
        {
            _gatewayList = gatewayList;
            _ownList = ownList;
            _logger = logger;
            _clock = clock ?? (() => DateTime.UtcNow);
        }

        /// <summary>
        /// The efforts of <paramref name="modelId"/> (<c>provider/id</c>; empty: no thinking to choose), or null when omp does not say them.
        /// Called for the front's connections: one of them renews an old gateway list while the others wait for it. The own list is
        /// renewed in the background, because a connected PC waits only seconds for its model list.
        /// </summary>
        public async Task<IReadOnlyList<string>?> LookupAsync(string modelId)
        {
            await _reading.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_clock() - _readUtc >= CacheTime)
                {
                    await ReadGatewayAsync().ConfigureAwait(false);
                    Task.Run(() => ReadOwnAsync(wait: false)).Forget(_logger, "model share efforts");
                }
            }
            finally { _reading.Release(); }

            if (!_served.TryGetValue(modelId, out var efforts)) return null;
            return efforts ?? (_own.TryGetValue(modelId, out var own) ? own : null);
        }

        /// <summary>Reads both lists now: before the front starts, then only from <see cref="LookupAsync"/>.</summary>
        public async Task ReadAsync()
        {
            await ReadGatewayAsync().ConfigureAwait(false);
            await ReadOwnAsync(wait: true).ConfigureAwait(false);
        }

        private async Task ReadGatewayAsync()
        {
            if (await ReadListAsync(_gatewayList).ConfigureAwait(false) is { } served) _served = served;
            _readUtc = _clock();
        }

        /// <param name="wait">An explicit read waits for a background read in progress, then judges the models still open.</param>
        private async Task ReadOwnAsync(bool wait)
        {
            if (wait) await _ownGate.WaitAsync().ConfigureAwait(false);
            else if (!_ownGate.Wait(0)) return;
            try
            {
                var open = new HashSet<string>(_served.Where(pair => pair.Value == null).Select(pair => pair.Key), StringComparer.Ordinal);
                if (open.IsSubsetOf(_asked) || _clock() < _nextOwnUtc) return;
                _nextOwnUtc = _clock() + OwnListInterval;
                if (await ReadListAsync(_ownList).ConfigureAwait(false) is not { } own) return;
                _asked = open;
                _own = own;
            }
            finally { _ownGate.Release(); }
        }

        private async Task<IReadOnlyDictionary<string, IReadOnlyList<string>?>?> ReadListAsync(Func<Task<string?>> read)
        {
            try
            {
                if (await read().ConfigureAwait(false) is { } text && Parse(text) is { } efforts) return efforts;
                _logger.Warn("Model sharing: omp did not list the thinking efforts of its models.");
            }
            catch (Exception ex) when (ex is HttpRequestException || ex is OperationCanceledException || ex is IOException || ex is ObjectDisposedException)
            {
                _logger.Warn("Model sharing: the thinking efforts of the models could not be read: " + ex.GetType().Name);
            }

            return null;
        }

        /// <summary>
        /// The efforts per <c>provider/id</c> of a <c>{ models: [...] }</c> list: empty for a model that does not reason, null for one whose row
        /// does not say (no <c>reasoning</c>, or a reasoning model without efforts: an empty list would switch its thinking off on the other
        /// PC). The gateway's list has them in <c>thinking.efforts</c>, the CLI's in <c>thinking</c> itself. Null: not such a list.
        /// </summary>
        private static IReadOnlyDictionary<string, IReadOnlyList<string>?>? Parse(string text)
        {
            try
            {
                using (var reader = new JsonTextReader(new StringReader(text)) { DateParseHandling = DateParseHandling.None })
                {
                    if ((JToken.Load(reader) as JObject).GetArray("models") is not { } models) return null;
                    var efforts = new Dictionary<string, IReadOnlyList<string>?>(StringComparer.Ordinal);
                    foreach (var model in models.OfType<JObject>())
                    {
                        if (model.GetString("provider") is not { } provider || model.GetString("id") is not { } id) continue;
                        // Only chat models think; the CLI lists no others.
                        if (model.GetString("kind") is { } kind && kind != "chat") continue;
                        IReadOnlyList<string>? listed = null;
                        if (model.GetBool("reasoning") is { } reasoning)
                        {
                            if (!reasoning) listed = Array.Empty<string>();
                            else if ((model.GetArray("thinking") ?? model.GetObject("thinking").GetArray("efforts")) is { } levels)
                            {
                                var usable = levels.Where(item => item.Type == JTokenType.String).Select(item => SetupSanitize.Token((string?)item)).OfType<string>().ToArray();
                                if (usable.Length > 0) listed = usable;
                            }
                        }

                        efforts[provider + "/" + id] = listed;
                    }

                    return efforts;
                }
            }
            catch (JsonException) { return null; }
        }
    }
}
