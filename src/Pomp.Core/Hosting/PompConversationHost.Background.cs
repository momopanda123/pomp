using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Pomp.Features;
using Pomp.Internal;
using Pomp.Ui;

namespace Pomp.Hosting
{
    public sealed partial class PompConversationHost
    {
        private const int MaxUnseenCompletedPerWorkspace = 50;
        private static readonly TimeSpan BackgroundSweepInterval = TimeSpan.FromSeconds(5);

        private sealed class BackgroundRecord
        {
            public string Root { get; set; } = "";
            public ConversationPartnerPayload Partner { get; set; } = new ConversationPartnerPayload();
            public string? KnownTitle { get; set; }
            public bool WasActive { get; set; }
            public bool ManuallyStopped { get; set; }
            public DateTimeOffset? IdleSinceUtc { get; set; }
        }

        private sealed class UnseenCompletedRecord
        {
            public string Root { get; set; } = "";
            public string SessionId { get; set; } = "";
            public ConversationPartnerPayload Partner { get; set; } = new ConversationPartnerPayload();
            public string? Title { get; set; }
            public DateTimeOffset CompletedUtc { get; set; }
        }

        private readonly Dictionary<PompSession, BackgroundRecord> _background = new Dictionary<PompSession, BackgroundRecord>();
        private readonly Dictionary<string, UnseenCompletedRecord> _unseenCompleted = new Dictionary<string, UnseenCompletedRecord>(StringComparer.Ordinal);
        private Timer? _backgroundReapTimer;
        private int _backgroundSweepScheduled;

        private BackgroundSessionPolicy BackgroundPolicy =>
            (_settings as IBackgroundSessionSettings)?.BackgroundSessions ?? BackgroundSessionPolicy.Default;

        private static bool SamePartner(ConversationPartnerPayload? a, ConversationPartnerPayload? b) =>
            a != null && b != null && string.Equals(a.Kind, b.Kind, StringComparison.Ordinal) && string.Equals(a.Id, b.Id, StringComparison.Ordinal);

        private static ConversationPartnerPayload CopyPartner(ConversationPartnerPayload value) =>
            new ConversationPartnerPayload { Kind = value.Kind, Id = value.Id };

        private static bool IsSessionActiveForBackground(PompSession session) =>
            session.ConversationRunning || session.ConversationWaiting || session.HasWorkAtRisk || session.IsConversationChangeBusy;

        private ConversationPartnerPayload BackgroundPartner(PompSession session)
        {
            lock (_gate)
                if (_background.TryGetValue(session, out var record)) return CopyPartner(record.Partner);
            return session.ConversationPartner;
        }

        private void EnsureBackgroundTimerLocked()
        {
            if (_disposed || _backgroundReapTimer != null) return;
            _backgroundReapTimer = new Timer(_ => ScheduleBackgroundSweep(), null, BackgroundSweepInterval, BackgroundSweepInterval);
        }

        private void StopBackgroundTimerIfEmptyLocked()
        {
            if (_background.Count > 0 || _backgroundReapTimer == null) return;
            var timer = _backgroundReapTimer;
            _backgroundReapTimer = null;
            timer.Dispose();
        }

        private void DemoteToBackgroundLocked(PompSession session, string root, ConversationPartnerPayload partner, DateTimeOffset? now = null)
        {
            var timestamp = now ?? DateTimeOffset.UtcNow;
            session.SetHiddenBackground(true);
            session.SetConversationSlot(null);
            var active = IsSessionActiveForBackground(session);
            _background[session] = new BackgroundRecord
            {
                Root = root,
                Partner = CopyPartner(partner),
                KnownTitle = session.ConversationTitle,
                WasActive = active,
                ManuallyStopped = false,
                IdleSinceUtc = active ? (DateTimeOffset?)null : timestamp,
            };
            EnsureBackgroundTimerLocked();
        }

        private void PromoteFromBackgroundLocked(PompSession session, string? targetSlot)
        {
            _background.Remove(session);
            session.SetHiddenBackground(false);
            session.SetConversationSlot(targetSlot);
            if (session.ConversationId is string id) _unseenCompleted.Remove(id);
            StopBackgroundTimerIfEmptyLocked();
        }

        private void ClearUnseenCompletedLocked(string? sessionId)
        {
            if (!string.IsNullOrEmpty(sessionId)) _unseenCompleted.Remove(sessionId!);
        }

        private void ClearAllBackgroundTrackingLocked()
        {
            foreach (var session in _background.Keys) session.SetHiddenBackground(false);
            _background.Clear();
            _unseenCompleted.Clear();
            StopBackgroundTimerIfEmptyLocked();
        }

        private UnseenCompletedRecord? GetUnseenCompleted(string root, string sessionId)
        {
            lock (_gate)
            {
                if (_unseenCompleted.TryGetValue(sessionId, out var record) && SameRoot(record.Root, root))
                    return new UnseenCompletedRecord
                    {
                        Root = record.Root, SessionId = record.SessionId,
                        Partner = CopyPartner(record.Partner), Title = record.Title, CompletedUtc = record.CompletedUtc,
                    };
                return null;
            }
        }

        /// <summary>Updates running/idle/completed-unseen tracking for a hidden background session and schedules cleanup when its idle timeout elapses.</summary>
        private void SyncBackgroundSessionState(PompSession session, DateTimeOffset? now = null)
        {
            var timestamp = now ?? DateTimeOffset.UtcNow;
            var needImmediateSweep = false;
            var policy = BackgroundPolicy;
            lock (_gate)
            {
                if (_disposed || !_background.TryGetValue(session, out var record)) return;
                if (session.ConversationTitle is string title && !string.IsNullOrWhiteSpace(title))
                    record.KnownTitle = title;

                var active = IsSessionActiveForBackground(session);
                if (active)
                {
                    record.WasActive = true;
                    record.IdleSinceUtc = null;
                    return;
                }

                if (record.IdleSinceUtc == null)
                {
                    record.IdleSinceUtc = timestamp;
                    if (record.WasActive && !record.ManuallyStopped && session.ConversationId is string finishedId && !string.IsNullOrEmpty(finishedId))
                    {
                        RecordUnseenCompletedLocked(record.Root, finishedId, record.Partner, record.KnownTitle, timestamp);
                    }
                }

                if (timestamp - record.IdleSinceUtc.Value >= TimeSpan.FromSeconds(policy.IdleTimeoutSeconds))
                    needImmediateSweep = true;
            }
            if (needImmediateSweep) ScheduleBackgroundSweep();
        }

        private void RecordUnseenCompletedLocked(string root, string sessionId, ConversationPartnerPayload partner, string? title, DateTimeOffset completedUtc)
        {
            _unseenCompleted[sessionId] = new UnseenCompletedRecord
            {
                Root = root,
                SessionId = sessionId,
                Partner = CopyPartner(partner),
                Title = title,
                CompletedUtc = completedUtc,
            };
            if (_unseenCompleted.Count <= MaxUnseenCompletedPerWorkspace) return;
            var oldest = _unseenCompleted.Values.OrderBy(r => r.CompletedUtc).FirstOrDefault();
            if (oldest != null) _unseenCompleted.Remove(oldest.SessionId);
        }

        private void ScheduleBackgroundSweep()
        {
            if (Interlocked.CompareExchange(ref _backgroundSweepScheduled, 1, 0) != 0) return;
            _tabCommands.Enqueue(() =>
            {
                Interlocked.Exchange(ref _backgroundSweepScheduled, 0);
                SweepBackgroundSessions();
                return Task.CompletedTask;
            }).Forget(_logger, "sweep idle background sessions");
        }

        /// <summary>Disposes hidden background sessions that have remained idle past <see cref="BackgroundSessionPolicy.IdleTimeoutSeconds"/>.</summary>
        internal int SweepBackgroundSessions(DateTimeOffset? now = null)
        {
            var timestamp = now ?? DateTimeOffset.UtcNow;
            var policy = BackgroundPolicy;
            var idleTimeout = TimeSpan.FromSeconds(policy.IdleTimeoutSeconds);
            List<PompSession>? toDispose = null;
            lock (_gate)
            {
                if (_disposed || _background.Count == 0) return 0;
                foreach (var pair in _background.ToArray())
                {
                    var session = pair.Key;
                    var record = pair.Value;
                    if (ReferenceEquals(session, _active)) continue;
                    if (session.ConversationTitle is string title && !string.IsNullOrWhiteSpace(title))
                        record.KnownTitle = title;
                    if (IsSessionActiveForBackground(session))
                    {
                        record.WasActive = true;
                        record.IdleSinceUtc = null;
                        continue;
                    }
                    if (record.IdleSinceUtc == null)
                    {
                        record.IdleSinceUtc = timestamp;
                        if (record.WasActive && !record.ManuallyStopped && session.ConversationId is string finishedId && !string.IsNullOrEmpty(finishedId))
                            RecordUnseenCompletedLocked(record.Root, finishedId, record.Partner, record.KnownTitle, timestamp);
                    }
                    if (timestamp - record.IdleSinceUtc.Value >= idleTimeout)
                    {
                        (toDispose ??= new List<PompSession>()).Add(session);
                    }
                }
            }
            if (toDispose == null || toDispose.Count == 0) return 0;
            foreach (var session in toDispose) RemoveChild(session);
            PublishTabs();
            return toDispose.Count;
        }

        /// <summary>
        /// Ensures room for one more hidden background session under <see cref="BackgroundSessionPolicy.MaxConcurrent"/>.
        /// Reaps the oldest already-idle background sessions first; throws when all slots are actively busy.
        /// </summary>
        private void EnsureBackgroundCapacity(string root, DateTimeOffset? now = null)
        {
            var timestamp = now ?? DateTimeOffset.UtcNow;
            var limit = BackgroundPolicy.MaxConcurrent;
            List<PompSession>? evict = null;
            lock (_gate)
            {
                var current = _background.Where(p => SameRoot(p.Value.Root, root)).ToList();
                if (current.Count < limit) return;

                var idle = current
                    .Where(p => !IsSessionActiveForBackground(p.Key))
                    .OrderBy(p => p.Value.IdleSinceUtc ?? timestamp)
                    .ToList();
                var needed = current.Count - limit + 1;
                if (idle.Count < needed)
                {
                    throw new InvalidOperationException(PompLanguage.Pick(
                        "동시 백그라운드 세션 상한({0}개)에 도달했어요. 진행 중인 백그라운드 대화가 끝나거나 중단한 뒤 다시 시도해 주세요.",
                        "Background session limit ({0}) reached. Wait for or stop an active background conversation before starting another.",
                        limit));
                }
                evict = new List<PompSession>(needed);
                for (var i = 0; i < needed; i++)
                {
                    var pair = idle[i];
                    if (pair.Value.WasActive && !pair.Value.ManuallyStopped && pair.Key.ConversationId is string finishedId && !string.IsNullOrEmpty(finishedId))
                        RecordUnseenCompletedLocked(pair.Value.Root, finishedId, pair.Value.Partner, pair.Key.ConversationTitle ?? pair.Value.KnownTitle, timestamp);
                    evict.Add(pair.Key);
                }
            }
            if (evict != null)
            {
                foreach (var session in evict) RemoveChild(session);
                PublishTabs();
            }
        }

        /// <summary>Disposes hidden background sessions and unseen completion markers belonging to a closing agent/team tab.</summary>
        private void ClosePartnerBackgroundSessions(string root, ConversationPartnerPayload partner)
        {
            List<PompSession>? toDispose = null;
            var changed = false;
            lock (_gate)
            {
                foreach (var pair in _background.ToArray())
                {
                    if (SameRoot(pair.Value.Root, root) && SamePartner(pair.Value.Partner, partner))
                        (toDispose ??= new List<PompSession>()).Add(pair.Key);
                }
                foreach (var pair in _unseenCompleted.ToArray())
                {
                    if (SameRoot(pair.Value.Root, root) && SamePartner(pair.Value.Partner, partner))
                    {
                        _unseenCompleted.Remove(pair.Key);
                        changed = true;
                    }
                }
            }
            if (toDispose != null)
            {
                foreach (var session in toDispose) RemoveChild(session);
                changed = true;
            }
            if (changed) PublishTabs();
        }

        /// <summary>Disposes all currently idle hidden background sessions (used on explicit host restart).</summary>
        private void DisposeIdleBackgroundSessions()
        {
            List<PompSession>? toDispose = null;
            var now = DateTimeOffset.UtcNow;
            lock (_gate)
            {
                foreach (var pair in _background.ToArray())
                {
                    if (IsSessionActiveForBackground(pair.Key)) continue;
                    if (pair.Value.WasActive && !pair.Value.ManuallyStopped && pair.Key.ConversationId is string finishedId && !string.IsNullOrEmpty(finishedId))
                        RecordUnseenCompletedLocked(pair.Value.Root, finishedId, pair.Value.Partner, pair.Key.ConversationTitle ?? pair.Value.KnownTitle, now);
                    (toDispose ??= new List<PompSession>()).Add(pair.Key);
                }
            }
            if (toDispose != null)
                foreach (var session in toDispose) RemoveChild(session);
        }

        private void StopBackgroundSession(string root, string sessionId)
        {
            PompSession? target;
            lock (_gate)
            {
                target = _channels.Keys.FirstOrDefault(s => s.ConversationId == sessionId && SameRoot(s.ConversationRoot, root));
                if (target != null && _background.TryGetValue(target, out var record))
                    record.ManuallyStopped = true;
                _unseenCompleted.Remove(sessionId);
            }
            if (target == null) throw new InvalidOperationException(PompLanguage.Pick("실행 중인 대화를 찾을 수 없어요.", "The running conversation was not found."));
            target.StopBackgroundWork();
            PublishTabs();
        }

        private List<BackgroundSessionPayload> BuildBackgroundSessionPayloads(string root, HashSet<string> openTabIds)
        {
            var result = new List<BackgroundSessionPayload>();
            var seenIds = new HashSet<string>(StringComparer.Ordinal);
            lock (_gate)
            {
                foreach (var pair in _background)
                {
                    var session = pair.Key;
                    var record = pair.Value;
                    if (!SameRoot(record.Root, root)) continue;
                    var id = session.ConversationId ?? session.JournalOwner.Id;
                    if (string.IsNullOrEmpty(id) || openTabIds.Contains(id!)) continue;
                    var running = session.ConversationRunning;
                    var waiting = session.ConversationWaiting;
                    var unseen = _unseenCompleted.ContainsKey(id!) && !running && !waiting;
                    var title = session.ConversationTitle ?? record.KnownTitle;
                    seenIds.Add(id!);
                    result.Add(new BackgroundSessionPayload
                    {
                        SessionId = id!,
                        Partner = CopyPartner(record.Partner),
                        Title = title,
                        IsRunning = running,
                        Waiting = waiting,
                        CompletedUnseen = unseen,
                        IsLive = true,
                    });
                }
                foreach (var unseen in _unseenCompleted.Values.OrderByDescending(r => r.CompletedUtc))
                {
                    if (!SameRoot(unseen.Root, root) || openTabIds.Contains(unseen.SessionId) || seenIds.Contains(unseen.SessionId)) continue;
                    seenIds.Add(unseen.SessionId);
                    result.Add(new BackgroundSessionPayload
                    {
                        SessionId = unseen.SessionId,
                        Partner = CopyPartner(unseen.Partner),
                        Title = unseen.Title,
                        IsRunning = false,
                        Waiting = false,
                        CompletedUnseen = true,
                        IsLive = false,
                    });
                }
            }
            return result;
        }

        internal int HiddenBackgroundCount { get { lock (_gate) return _background.Count; } }

        internal IReadOnlyList<BackgroundSessionPayload> SnapshotBackgroundSessions()
        {
            string root;
            lock (_gate) root = _root;
            if (root.Length == 0) return Array.Empty<BackgroundSessionPayload>();
            var open = new HashSet<string>(_tabs.Read(root).Conversations.Where(e => e.Open).Select(e => e.SessionId), StringComparer.Ordinal);
            return BuildBackgroundSessionPayloads(root, open);
        }

        private void DisposeBackgroundTimer()
        {
            Timer? timer;
            lock (_gate)
            {
                timer = _backgroundReapTimer;
                _backgroundReapTimer = null;
                _background.Clear();
                _unseenCompleted.Clear();
            }
            timer?.Dispose();
        }
    }
}
