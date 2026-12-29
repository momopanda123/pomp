using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Pomp.AgentClients;
using Pomp.Diagnostics;
using Pomp.Internal;
using Pomp.Tools;
using Pomp.Ui;

namespace Pomp.Hosting
{
    public sealed partial class PompSession
    {
        // The native engine can still publish get_state while this tab is talking to agy. Never
        // replace its own mode, nor let its replies clobber a selection or timer owned by ACP.
        private PompModePayload? _acpMode, _acpRestore;
        private string? _acpModeModel;
        // Whether the ACP chat's role and tool selection let it delegate; the native chat has CanUseHostUltraLocked.
        private bool _acpUltraAvailable = true;

        private PompModePayload AcpMode(SessionModePayload? change = null, PompModePayload? from = null,
            string phase = "ready", long? start = null, long? tokens = null, string? effort = null)
        {
            var policy = ModePolicy;
            var mode = change?.Mode ?? from?.Mode ?? PompModes.Normal;
            var persistent = PompModes.HasPersistent(mode);
            var workers = PompModes.HasUltra(mode) ? UltraWorkersOrDefault(change?.UltraWorkers ?? from?.UltraWorkers,
                change?.UltraWorker ?? from?.UltraWorker, change?.UltraThinking ?? from?.UltraThinking, policy.MaxUltraWorkers) : null;
            var minutes = from?.DurationMinutes ?? (int?)change?.MaxMinutes ?? policy.MaxMinutes;
            return new PompModePayload
            {
                Mode = mode, PersistentAvailable = true, UltraAvailable = _acpUltraAvailable, PersistentManaged = true, UltraManaged = true,
                Confirm = policy.Confirm, MaxMinutes = policy.MaxMinutes, TokenLimit = from?.TokenLimit ?? policy.TokenLimit,
                DurationMinutes = persistent ? minutes : null,
                PersistentThinking = persistent ? change?.PersistentThinking ?? from?.PersistentThinking : null,
                UltraWorkers = workers, UltraWorker = workers?[0].Worker, UltraThinking = workers?[0].Thinking,
                MaxUltraWorkers = policy.MaxUltraWorkers,
                // SentMode, SentTier and ResponseTier stay empty: a run that started says nothing about the request on the wire.
                Phase = phase, StartedAt = start, Tokens = tokens, Effort = effort,
                Deadline = persistent ? start + minutes * 60000L : null,
            };
        }

        /// <summary>
        /// Reads the agent's role outside the state lock (it is a file) and the tool selection; true when Ultra became available or
        /// unavailable. A running turn keeps the role and the selection it started with.
        /// </summary>
        private bool RefreshAcpUltra(AcpClient client)
        {
            lock (_stateLock) if (_acpClient != client || _acpRun != null || _acpMode == null) return false;
            var available = AcpCurrentRolePolicy(client).CheckRoleAndToggles("call_mcp_tool", HostControlTools.DelegateTask, new JObject(),
                readOnlyRun: false, AcpDisabledToolsSnapshot()) == null;
            lock (_stateLock)
            {
                if (_acpClient != client || _acpRun != null || _acpMode == null) return false;
                _acpUltraAvailable = available;
                if (_acpMode.UltraAvailable == available) return false;
                _acpMode.UltraAvailable = available;
                return true;
            }
        }

        // A different main model starts with a fresh run (without Persistent), not a new Ultra worker selection.
        private PompModePayload AcpModeForModel(PompModePayload? previous) => previous?.HasUltra == true
            ? AcpMode(new SessionModePayload { Mode = PompModes.Ultra }, previous) : AcpMode();

        private void ResetAcpModeLocked(AcpClient? client, PompModePayload? selection = null)
        {
            if (_acpRestore != null) _oneShotRestore = null;
            _acpRestore = null;
            _acpModeModel = client?.Model.Id;
            _acpMode = selection ?? (client == null ? null : AcpMode());
        }

        private void ValidateAcpUltraWorkers(AcpClient client, List<UltraWorkerEntry>? workers)
        {
            if (workers == null || _partner.Kind == "team") return;
            foreach (var entry in workers) ResolveAcpWorker(entry.Worker, entry.Thinking, client);
        }

        private static void ValidateAcpFixedEffort(string level, string? current, JArray levels)
        {
            if (current == null || !levels.Values<string>().Contains(current) || !levels.Values<string>().Contains(level))
                throw new InvalidOperationException(PompLanguage.Pick("지원하지 않는 추론 수준입니다.", "Unsupported thinking level."));
        }

        private static string? AcpEffort(PompModePayload mode, string? current, JArray levels, string body)
        {
            if (!mode.HasPersistent || mode.PersistentThinking is not string level) return current;
            if (level != "auto")
            {
                // The provider can refresh its options between selection and dispatch.
                ValidateAcpFixedEffort(level, current, levels);
                return level;
            }
            if (current == null || levels.Count < 2 || !levels.Values<string>().Contains(current)) return current;
            if (levels.Values<string>().Contains("auto")) return "auto";

            // Never infer the order of opaque choices from their position in the provider's menu.
            // Prefer ordinary low/medium/high over extremes, but still adapt on a sparse scale.
            int lowest = int.MaxValue, highest = -1;
            string? first = null, last = null, low = null, medium = null, high = null;
            foreach (var choice in levels.Values<string>())
            {
                var rank = AcpEffortRank(choice);
                if (rank < 0) continue;
                if (rank < lowest) { lowest = rank; first = choice; }
                if (rank > highest) { highest = rank; last = choice; }
                if (choice == "low") low = choice;
                if (choice == "medium") medium = choice;
                if (choice == "high") high = choice;
            }
            if (lowest >= highest) return current;
            var light = low != null && low != last ? low : first;
            var heavy = high != null && high != first ? high : last;
            return AcpRequestGrade(PromptDisplay.UserPreview(body)) switch
            {
                "high" => heavy,
                "medium" => medium ?? light,
                _ => light,
            };
        }

        private static int AcpEffortRank(string? level) => level?.ToLowerInvariant() switch
        {
            "off" or "none" => 0, "minimal" => 1, "low" => 2, "medium" => 3,
            "high" => 4, "xhigh" or "extra" => 5, "max" => 6, _ => -1,
        };

        /// <summary>The level itself, else the closest supported one below it, else the lowest above it. Null keeps the model's own default.</summary>
        internal static string? FitAcpEffort(string level, JArray levels)
        {
            var wanted = AcpEffortRank(level);
            string? below = null, above = null;
            foreach (var choice in levels.Values<string>())
            {
                if (string.Equals(choice, level, StringComparison.OrdinalIgnoreCase)) return choice;
                var rank = AcpEffortRank(choice);
                if (wanted < 0 || rank < 0) continue;
                if (rank <= wanted) { if (below == null || rank > AcpEffortRank(below)) below = choice; }
                else if (above == null || rank < AcpEffortRank(above)) above = choice;
            }
            return below ?? above;
        }

        private static string AcpRequestGrade(string text)
        {
            // Slash commands keep their leading slash on the wire, so references follow rather than precede them.
            if (text.StartsWith("/", StringComparison.Ordinal))
            {
                var suffix = text.IndexOf(PromptDisplay.AttachmentsHeader(false), StringComparison.Ordinal);
                if (suffix < 0) suffix = text.IndexOf(PromptDisplay.AttachmentsHeader(true), StringComparison.Ordinal);
                if (suffix >= 2 && text[suffix - 2] == '\n' && text[suffix - 1] == '\n') text = text.Substring(0, suffix - 2);
            }

            // Count substantive clauses rather than matching vocabulary or counting blank lines and punctuation.
            var size = EstimateTokens(text);
            if (size >= 48) return "high";
            int clauses = 0, letters = 0;
            for (var i = 0; i < text.Length; i++)
            {
                var c = text[i];
                if (char.IsLetterOrDigit(c))
                {
                    if (++letters == 4) clauses++;
                    if (clauses == 3) return "high";
                }
                else if (c is '\r' or '\n' or ';' or '。' or '；' ||
                    ((c is '.' or '?' or '!' or ',') && i + 1 < text.Length && char.IsWhiteSpace(text[i + 1])))
                    letters = 0;
            }
            return size >= 16 || clauses >= 2 ? "medium" : "low";
        }

        private Task ChangeAcpModeAsync(SessionModePayload request, SessionModeResultPayload result, AcpClient client, string model)
        {
            try
            {
                RequireAcpWorkspace(ConversationRoot);
                if (request.HasUltra)
                {
                    if (RefreshAcpUltra(client)) PublishAcpInfo();
                    lock (_stateLock) if (!_acpUltraAvailable) throw new InvalidOperationException(ModeUnavailableMessage);
                }
                ValidateAcpUltraWorkers(client, request.UltraWorkers);
                if (!request.HasPersistent && request.MaxMinutes != null) throw new ArgumentException(ModeChangedMessage);
                if (request.HasPersistent)
                {
                    if (request.MaxMinutes is JToken limit && (PositiveInteger(limit) is not long n || n > ModePolicy.MaxMinutes))
                        throw new InvalidOperationException(PompLanguage.Pick("시간 제한: 1~{0}분", "Time limit: 1–{0} min", ModePolicy.MaxMinutes));
                    if (request.PersistentThinking is { } level && level != "auto")
                        ValidateAcpFixedEffort(level, client.Thinking, client.ThinkingLevels);
                }
                if (_goalRunner?.IsExecuting == true) throw new InvalidOperationException(ModeBusyMessage);
                SessionInfoPayload info;
                lock (_stateLock)
                {
                    if (client != _acpClient || model != client.Model.Id || _acpMode == null ||
                        (request.SessionId != null && request.SessionId != _info.SessionId) ||
                        (request.RestoreMode != null && request.RestoreMode != _acpMode.Mode)) throw new InvalidOperationException(ModeChangedMessage);
                    if (ModeBusyLocked()) throw new InvalidOperationException(ModeBusyMessage);
                    _acpRestore = request.RestoreMode == null ? null : _acpMode;
                    _oneShotRestore = request.RestoreMode;
                    _acpMode = AcpMode(request);
                    info = _info = CloneInfo(_info);
                }
                RefreshAcpBrief();
                PostSessionInfo(info);
                result.Ok = true;
            }
            catch (Exception ex) { result.Error = ex.Message; }
            finally { lock (_stateLock) _modeRequestPending = false; }
            _ui.Post(UiMessageTypes.SessionModeResult, result, UiDelivery.State);
            return Task.CompletedTask;
        }

        private bool RestoreAcpMode()
        {
            SessionInfoPayload info;
            lock (_stateLock)
            {
                if (_acpRestore == null || _acpRun != null) return false;
                _acpMode = _acpRestore;
                _acpRestore = null; _oneShotRestore = null;
                info = _info = CloneInfo(_info);
            }
            RefreshAcpBrief();
            PostSessionInfo(info);
            return true;
        }

        private void AcpPhase(AcpRun run, string phase)
        {
            if (run.Mode.Mode == "normal") return;
            SessionInfoPayload info;
            lock (_stateLock)
            {
                // A token update or a rest decided just before Stop must not overwrite the final phase.
                if (run != _acpRun || (phase is "running" or "resting" && run.Stop.IsCancellationRequested)) return;
                _acpMode = AcpMode(from: run.Mode, phase: phase, start: run.StartedAt, tokens: run.DisplayTokens, effort: run.Effort);
                info = _info = CloneInfo(_info);
            }
            PostSessionInfo(info);
        }

        private void LimitAcpRun(AcpRun run, string reason)
        {
            lock (_stateLock)
            {
                if (run != _acpRun || run.Stop.IsCancellationRequested || run.Limit != null) return;
                run.Limit = reason;
            }
            Cancel(run.Stop);
        }

        private void ObserveAcpTokens(AcpClient client, long? reported, long estimated = 0)
        {
            AcpRun? run;
            bool limited = false;
            bool publish = false;
            long delta = 0;
            lock (_stateLock)
            {
                run = _acpRun;
                if (_acpClient != client || run == null) return;
                var prevTotal = Math.Max(run.Tokens ?? 0, run.Estimate);
                if (reported != null) run.Tokens = reported;
                else if (estimated > 0) run.Estimate += estimated;
                else return;
                var nextTotal = Math.Max(run.Tokens ?? 0, run.Estimate);
                delta = Math.Max(0, nextTotal - prevTotal);
                if (run.Mode.Mode != "normal")
                {
                    limited = run.Mode.HasPersistent && run.Mode.TokenLimit > 0 && nextTotal + run.WorkerTokens >= run.Mode.TokenLimit;
                    if (limited && run.Tokens == null) run.Tokens = run.Estimate;
                    // Not every CLI reports a running total, so estimates also move the live count, once a second.
                    // They must not end a displayed rest.
                    var now = Stopwatch.GetTimestamp();
                    publish = !limited && (reported != null || (run.Sleep == null && now - run.LastTokenPostTick >= Stopwatch.Frequency));
                    if (publish) run.LastTokenPostTick = now;
                }
            }
            if (delta > 0)
            {
                Interlocked.Add(ref _usageTokens, delta);
                CheckAutomationBudget();
            }
            if (limited) LimitAcpRun(run, "limited");
            else if (publish) AcpPhase(run, "running");
        }

        /// <summary>Adds what one delegated job used to its turn and to the conversation; returns the job's tokens so far.</summary>
        private long ObserveAcpWorkerTokens(AcpRun run, WorkerTask job, long? reportedTotal, (long Work, long Budget) reportedDelta,
            long estimatedDelta, bool forcePublish)
        {
            long tokens, delta;
            bool publish, limited;
            lock (_stateLock)
            {
                if (_acpRun != run) return job.EffectiveTokens;
                delta = job.AddTokens(reportedTotal, reportedDelta, estimatedDelta);
                tokens = job.EffectiveTokens;
                var now = Stopwatch.GetTimestamp();
                limited = run.Mode.HasPersistent && run.Mode.TokenLimit > 0 &&
                    Math.Max(run.Tokens ?? 0, run.Estimate) + run.WorkerTokens >= run.Mode.TokenLimit;
                publish = !limited && run.Mode.Mode != "normal" && !run.Stop.IsCancellationRequested && (forcePublish || reportedTotal.HasValue ||
                    reportedDelta.Budget > 0 || (delta > 0 && now - run.LastTokenPostTick >= Stopwatch.Frequency));
                if (publish) run.LastTokenPostTick = now;
            }
            if (delta > 0)
            {
                Interlocked.Add(ref _usageTokens, delta);
                CheckAutomationBudget();
            }
            if (limited) LimitAcpRun(run, "limited");
            else if (publish) AcpPhase(run, "running");
            return tokens;
        }

        private async Task<HostToolResult> AcpClockAsync(AcpRun run, HostToolInvocation call, CancellationToken token)
        {
            if (!run.Mode.HasPersistent) return HostToolResult.Error("Clock tools require an active Persistent request.");
            var end = DateTimeOffset.FromUnixTimeMilliseconds(run.StartedAt + run.Mode.DurationMinutes!.Value * 60000L);
            if (call.ToolName == "current_time")
                return HostToolResult.Text(string.Format(CultureInfo.InvariantCulture, "UTC {0:u}; deadline {1:u}.", DateTimeOffset.UtcNow, end));
            if (PositiveInteger(call.Arguments["duration_ms"]) is not long milliseconds || milliseconds > 43200000)
                return HostToolResult.Error("duration_ms must be an integer from 1 to 43200000.");
            CancellationTokenSource sleep;
            lock (_stateLock)
            {
                // The end of the run disposes its Stop only after it has cleared _acpRun under this lock.
                if (run != _acpRun || run.Sleep != null) return HostToolResult.Error("No active request, or another sleep is pending.");
                run.Sleep = sleep = CancellationTokenSource.CreateLinkedTokenSource(token, run.Stop.Token);
            }
            using var owned = sleep;
            AcpPhase(run, "resting");
            try
            {
                await Task.Delay((int)milliseconds, sleep.Token).ConfigureAwait(false);
                return HostToolResult.Text("Wait completed.");
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested && !run.Stop.IsCancellationRequested)
            {
                return HostToolResult.Text("Sleep interrupted by new input.");
            }
            finally
            {
                lock (_stateLock) run.Sleep = null;
                if (!run.Stop.IsCancellationRequested) AcpPhase(run, "running");
            }
        }
    }
}
