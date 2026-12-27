using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Pomp.Bridge;
using Pomp.Diagnostics;
using Pomp.Features;
using Pomp.Hosting;
using Pomp.Permissions;
using Pomp.Protocol;
using Pomp.Tools;
using Pomp.Ui;

internal static class BackgroundSessionChecks
{
    private const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance;

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class PolicySettings : IPompSettings, IBackgroundSessionSettings
    {
        public BackgroundSessionPolicy BackgroundSessions { get; set; } = BackgroundSessionPolicy.Default;
        public OmpApprovalMode ApprovalMode => OmpApprovalMode.AlwaysAsk;
        public IReadOnlyCollection<string> AlwaysAllowedPolicyKeys => Array.Empty<string>();
        public void AddAlwaysAllowed(string key) { }
        public void RemoveAlwaysAllowed(string key) { }
        public event EventHandler? Changed;
        public void RaiseChanged() => Changed?.Invoke(this, EventArgs.Empty);
        public string? OmpExecutablePath => null;
        public string? Model => null;
        public string? ThinkingLevel => null;
        public string? ExtraArguments => null;
        public bool LoadOmpExtensions => true;
        public bool LoadDiscoveredOmpExtensions => false;
        public bool BlockOmpNetworkTools => true;
        public bool VerifyAfterEdits => false;
        public bool IncludeEditorContextByDefault => false;
        public bool ComposerPredictions => false;
        public bool WordCompletion => false;
        public bool ShowTurnBenchmarks => false;
        public bool AutoExpandThinking => false;
        public bool ShowRemainingQuota => false;
    }

    internal static void Run(string root)
    {
        // 1. BackgroundSessionPolicy defaults and clamping.
        Check(BackgroundSessionPolicy.Default.IdleTimeoutSeconds == 60, "Default idle timeout must be 60 seconds.");
        Check(BackgroundSessionPolicy.Default.MaxConcurrent == 5, "Default max concurrent background sessions must be 5.");
        Check(new BackgroundSessionPolicy(-10, 0).IdleTimeoutSeconds == 0, "Idle timeout below 0 must clamp to 0.");
        Check(new BackgroundSessionPolicy(-10, 0).MaxConcurrent == 1, "Max concurrent below 1 must clamp to 1.");
        Check(new BackgroundSessionPolicy(99999, 999).IdleTimeoutSeconds == 3600, "Idle timeout above 3600 must clamp to 3600.");
        Check(new BackgroundSessionPolicy(99999, 999).MaxConcurrent == 20, "Max concurrent above 20 must clamp to 20.");

        // 2. ConversationTabStore.ObserveBackground keeps open tabs untouched, and Observe(replaceSlot: true) preserves 1 tab per partner.
        var ws = Directory.CreateDirectory(Path.Combine(root, "bg-sessions-ws")).FullName;
        var data = Directory.CreateDirectory(Path.Combine(root, "bg-sessions-data")).FullName;
        var tabs = new ConversationTabStore(data, NullPompLogger.Instance);
        var pomp = new ConversationPartnerPayload { Kind = "agent", Id = "pomp" };
        var arch = new ConversationPartnerPayload { Kind = "agent", Id = "architect" };

        tabs.Observe(ws, "s-pomp-1", pomp);
        tabs.Observe(ws, "s-arch-1", arch);
        tabs.ObserveBackground(ws, "s-pomp-bg", pomp);
        var openIds = tabs.Read(ws).Conversations.Where(c => c.Open).Select(c => c.SessionId).ToArray();
        Check(openIds.SequenceEqual(new[] { "s-pomp-1", "s-arch-1" }), "ObserveBackground must not open or replace visible tabs.");
        Check(tabs.Get(ws, "s-pomp-bg").Id == "pomp", "ObserveBackground must record partner ownership.");

        // Replacing visible tab in place with a previously slotted session keeps exact tab order and clears old slot.
        tabs.Observe(ws, "s-pomp-oldslot", pomp, slot: Guid.NewGuid().ToString("N"));
        tabs.Close(ws, "s-pomp-oldslot");
        tabs.Observe(ws, "s-pomp-oldslot", pomp, slot: null, replaceSlot: true);
        var afterReplace = tabs.Read(ws).Conversations.Where(c => c.Open).ToArray();
        Check(afterReplace.Select(c => c.SessionId).SequenceEqual(new[] { "s-pomp-oldslot", "s-arch-1" }) && afterReplace[0].Slot == null,
            "Observe(replaceSlot: true) must swap into the agent's single visible tab without duplicating tabs.");

        // 2b. PompSession.ConversationObserved on a primary managed tab (ConversationSlot == null) must clear a legacy slot
        //     when switching to an older slotted conversation, never leaving two open tabs for the same agent.
        var obsWs = Directory.CreateDirectory(Path.Combine(root, "obs-slot-ws")).FullName;
        var obsData = Directory.CreateDirectory(Path.Combine(root, "obs-slot-data")).FullName;
        var obsProfile = new OfflineKnowledgeHost(obsWs, obsData);
        var obsTabs = new ConversationTabStore(obsData, NullPompLogger.Instance);
        var dev = new ConversationPartnerPayload { Kind = "agent", Id = "developer" };
        obsTabs.Observe(obsWs, "s-dev-1", dev);
        obsTabs.Observe(obsWs, "s-pomp-live", pomp);
        obsTabs.Observe(obsWs, "s-pomp-legacy", pomp, slot: Guid.NewGuid().ToString("N"));
        obsTabs.Close(obsWs, "s-pomp-legacy");
        using (var obsHost = new PompConversationHost(new PolicySettings(), obsProfile, obsProfile, NullPompLogger.Instance, () => new CustomToolRegistry()))
        {
            var child = (PompSession)typeof(PompConversationHost).GetMethod("CreateChild", Private)!.Invoke(obsHost, null)!;
            typeof(PompSession).GetField("_workingDirectory", Private)!.SetValue(child, obsWs);
            typeof(PompSession).GetField("_partner", Private)!.SetValue(child, pomp);
            typeof(PompSession).GetField("_partnerSession", Private)!.SetValue(child, "s-pomp-live");
            typeof(PompSession).GetMethod("ConversationObserved", Private)!.Invoke(child, new object?[] { "s-pomp-legacy" });
        }
        var obsOpen = obsTabs.Read(obsWs).Conversations.Where(c => c.Open).ToArray();
        Check(obsOpen.Select(c => c.SessionId).SequenceEqual(new[] { "s-dev-1", "s-pomp-legacy" }) && obsOpen[1].Slot == null,
            "ConversationObserved on a primary tab must replace the agent's single tab in place without creating POMP (2). Open: "
            + string.Join(", ", obsOpen.Select(c => $"{c.SessionId}({c.Partner.Id},slot={c.Slot ?? "null"})")));

        // 2c. ResolveHistoryOwnerId falls back to the partner's open primary tab when opening a legacy-slotted session from another agent's tab,
        //     and does not hijack an unrelated dedicated slot tab.
        var resolveOwner = typeof(PompConversationHost).GetMethod("ResolveHistoryOwnerId", BindingFlags.NonPublic | BindingFlags.Static)!;
        using (var resolveHost = new PompConversationHost(new PolicySettings(), obsProfile, obsProfile, NullPompLogger.Instance, () => new CustomToolRegistry()))
        {
            var devChild = (PompSession)typeof(PompConversationHost).GetMethod("CreateChild", Private)!.Invoke(resolveHost, null)!;
            var snap = obsTabs.Read(obsWs);
            var crossPartnerOwner = (string?)resolveOwner.Invoke(null, new object?[] { snap, pomp, "dead-legacy-slot", devChild, dev, "s-dev-1" });
            Check(crossPartnerOwner == "s-pomp-legacy", "Cross-partner open of a legacy-slotted session must resolve to the partner's open primary tab, got: " + crossPartnerOwner);

            var autoChild = (PompSession)typeof(PompConversationHost).GetMethod("CreateChild", Private)!.Invoke(resolveHost, null)!;
            autoChild.SetConversationSlot("dedicated-auto-slot");
            var fromDedicatedSlot = (string?)resolveOwner.Invoke(null, new object?[] { snap, pomp, null, autoChild, pomp, "s-pomp-auto" });
            Check(fromDedicatedSlot == "s-pomp-legacy", "Opening a primary conversation from a dedicated slot must target the primary tab, not overwrite the dedicated slot.");
        }

        // 3. UiHub.FirstPromptTitle extracts single-line trimmed title capped at 120 chars.
        var hub = new UiHub(NullPompLogger.Instance);
        hub.Post(UiMessageTypes.ChatTurnStarted, new ChatTurnStartedPayload { PromptId = "p1", Text = "  첫 번째\r\n\t질문   내용  " + new string('x', 150) });
        var firstTitle = hub.FirstPromptTitle();
        Check(firstTitle != null && firstTitle.StartsWith("첫 번째 질문 내용 ", StringComparison.Ordinal) && firstTitle.Length == 120,
            "UiHub.FirstPromptTitle must collapse whitespace and cap at 120 chars: " + firstTitle);

        // 4. PompConversationHost hidden background lifecycle: unseen completion, idle auto-reap, concurrency cap, and tab close.
        var hostWs = Directory.CreateDirectory(Path.Combine(root, "bg-host-ws")).FullName;
        var hostData = Directory.CreateDirectory(Path.Combine(root, "bg-host-data")).FullName;
        var profile = new OfflineKnowledgeHost(hostWs, hostData);
        var settings = new PolicySettings { BackgroundSessions = new BackgroundSessionPolicy(idleTimeoutSeconds: 60, maxConcurrent: 2) };
        using var host = new PompConversationHost(settings, profile, profile, NullPompLogger.Instance, () => new CustomToolRegistry());
        typeof(PompConversationHost).GetField("_root", Private)!.SetValue(host, hostWs);

        var createChild = typeof(PompConversationHost).GetMethod("CreateChild", Private)!;
        var demote = typeof(PompConversationHost).GetMethod("DemoteToBackgroundLocked", Private)!;
        var sync = typeof(PompConversationHost).GetMethod("SyncBackgroundSessionState", Private)!;
        var ensureCap = typeof(PompConversationHost).GetMethod("EnsureBackgroundCapacity", Private)!;
        var closePartner = typeof(PompConversationHost).GetMethod("ClosePartnerBackgroundSessions", Private)!;
        var stopBg = typeof(PompConversationHost).GetMethod("StopBackgroundSession", Private)!;

        PompSession MakeLiveSession(string id, string promptText, bool running)
        {
            var s = (PompSession)createChild.Invoke(host, null)!;
            typeof(PompSession).GetField("_workingDirectory", Private)!.SetValue(s, hostWs);
            var info = (SessionInfoPayload)typeof(PompSession).GetField("_info", Private)!.GetValue(s)!;
            info.SessionId = id;
            info.IsStreaming = running;
            var sHub = (UiHub)typeof(PompSession).GetField("_ui", Private)!.GetValue(s)!;
            sHub.Post(UiMessageTypes.ChatTurnStarted, new ChatTurnStartedPayload { PromptId = "p-" + id, Text = promptText });
            return s;
        }

        void SetRunning(PompSession s, bool running)
        {
            var info = (SessionInfoPayload)typeof(PompSession).GetField("_info", Private)!.GetValue(s)!;
            info.IsStreaming = running;
        }

        var t0 = new DateTimeOffset(2026, 12, 19, 8, 0, 0, TimeSpan.Zero);
        var bg1 = MakeLiveSession("bg-s1", "리팩터링 분석해줘", running: true);
        var bg2 = MakeLiveSession("bg-s2", "테스트 추가해줘", running: true);
        demote.Invoke(host, new object?[] { bg1, hostWs, pomp, t0 });
        demote.Invoke(host, new object?[] { bg2, hostWs, pomp, t0 });

        Check(host.HiddenBackgroundCount == 2, "Expected 2 live hidden background sessions.");
        var snapRunning = host.SnapshotBackgroundSessions();
        Check(snapRunning.Count == 2 && snapRunning.All(b => b.IsLive && b.IsRunning && !b.CompletedUnseen),
            "Live running background sessions must report IsLive=true, IsRunning=true, CompletedUnseen=false.");
        Check(snapRunning.Single(b => b.SessionId == "bg-s1").Title == "리팩터링 분석해줘",
            "Background session must surface FirstPromptTitle when SessionName is empty.");

        // Concurrency cap = 2 while both are busy: EnsureBackgroundCapacity must refuse.
        var refused = false;
        try { ensureCap.Invoke(host, new object?[] { hostWs, t0 }); }
        catch (TargetInvocationException ex) when (ex.InnerException is InvalidOperationException) { refused = true; }
        Check(refused, "EnsureBackgroundCapacity must refuse when all MaxConcurrent slots are actively busy.");

        // bg1 finishes while off screen -> CompletedUnseen becomes true, still live before 60s idle timeout.
        SetRunning(bg1, false);
        sync.Invoke(host, new object?[] { bg1, t0.AddSeconds(10) });
        Check(host.SweepBackgroundSessions(t0.AddSeconds(50)) == 0, "Idle background session must not be reaped before IdleTimeoutSeconds.");
        var snapDoneLive = host.SnapshotBackgroundSessions().Single(b => b.SessionId == "bg-s1");
        Check(snapDoneLive.IsLive && !snapDoneLive.IsRunning && snapDoneLive.CompletedUnseen,
            "Finished background session must report CompletedUnseen=true while still live during grace period.");

        // After 60s idle (t0 + 75s): SweepBackgroundSessions disposes bg1's engine while preserving CompletedUnseen!
        Check(host.SweepBackgroundSessions(t0.AddSeconds(75)) == 1, "Idle background session must be reaped after IdleTimeoutSeconds.");
        Check(host.HiddenBackgroundCount == 1, "Only bg2 should remain live after bg1 is reaped.");
        var snapReaped = host.SnapshotBackgroundSessions().Single(b => b.SessionId == "bg-s1");
        Check(!snapReaped.IsLive && !snapReaped.IsRunning && snapReaped.CompletedUnseen && snapReaped.Title == "리팩터링 분석해줘",
            "Reaped background session must keep CompletedUnseen=true and Title until the user opens it.");

        // Idle eviction under cap: bg3 added (count=2 with bg2 busy), bg3 finishes -> EnsureBackgroundCapacity evicts idle bg3 to make room!
        var bg3 = MakeLiveSession("bg-s3", "빌드 확인", running: true);
        demote.Invoke(host, new object?[] { bg3, hostWs, pomp, t0.AddSeconds(80) });
        SetRunning(bg3, false);
        sync.Invoke(host, new object?[] { bg3, t0.AddSeconds(85) });
        ensureCap.Invoke(host, new object?[] { hostWs, t0.AddSeconds(90) });
        Check(host.HiddenBackgroundCount == 1, "EnsureBackgroundCapacity must evict oldest idle background session to make room.");
        Check(host.SnapshotBackgroundSessions().Any(b => b.SessionId == "bg-s3" && !b.IsLive && b.CompletedUnseen),
            "Evicted idle background session must retain its CompletedUnseen dot.");

        // Manual stop prevents firing an unseen completion mark and IdleTimeoutSeconds=0 reaps immediately.
        settings.BackgroundSessions = new BackgroundSessionPolicy(idleTimeoutSeconds: 0, maxConcurrent: 2);
        stopBg.Invoke(host, new object[] { hostWs, "bg-s2" });
        SetRunning(bg2, false);
        sync.Invoke(host, new object?[] { bg2, t0.AddSeconds(100) });
        Check(host.SweepBackgroundSessions(t0.AddSeconds(100)) == 1, "IdleTimeoutSeconds=0 must reap idle background session immediately.");
        Check(!host.SnapshotBackgroundSessions().Any(b => b.SessionId == "bg-s2"),
            "Manually stopped background session must NOT trigger an unseen completion mark.");

        // Closing the partner's primary tab clears remaining unseen markers and any hidden sessions for that partner.
        closePartner.Invoke(host, new object[] { hostWs, pomp });
        Check(host.SnapshotBackgroundSessions().Count == 0, "Closing the partner's primary tab must clear its background sessions and unseen markers.");

        // 5. AgentRunHistory records TargetSessionId for relayed runs and resolves legacy relay-* entries from sender session journals.
        var relayWs = Directory.CreateDirectory(Path.Combine(root, "relay-history-ws")).FullName;
        var relayData = Directory.CreateDirectory(Path.Combine(root, "relay-history-data")).FullName;
        var runHistory = new AgentRunHistory(relayData, relayWs, NullPompLogger.Instance);
        var newRunId = runHistory.Begin("s-pomp-src", new AgentRunTargetPayload { Kind = "agent", Id = "developer", Title = "Developer" },
            "테스트", promptId: "relay-new-1");
        Check(runHistory.SetTargetSession(newRunId, "s-dev-target"), "SetTargetSession must persist the target channel session ID.");
        Check(!runHistory.SetTargetSession(newRunId, "s-dev-target"), "Duplicate SetTargetSession must be a no-op.");
        runHistory.End(newRunId, "completed", "s-dev-target");
        var freshHistory = new AgentRunHistory(relayData, relayWs, NullPompLogger.Instance);
        var savedEntry = freshHistory.View().Entries.Single(e => e.Id == newRunId);
        Check(savedEntry.SessionId == "s-pomp-src" && savedEntry.TargetSessionId == "s-dev-target",
            $"Expected SessionId=s-pomp-src and TargetSessionId=s-dev-target, got {savedEntry.SessionId} / {savedEntry.TargetSessionId}");

        // Legacy relay-* entry without TargetSessionId resolves from sender session's pomp-relay result record (read-only).
        var legacyRunId = freshHistory.Begin("s-pomp-legacy-src", new AgentRunTargetPayload { Kind = "team", Id = "t1", Title = "t1" },
            "팀 승인 확인", promptId: "relay-legacy-99");
        freshHistory.End(legacyRunId, "completed");
        var sessionsDir = Directory.CreateDirectory(Path.Combine(relayWs, ".pomp", "local", "sessions")).FullName;
        var journalPath = Path.Combine(sessionsDir, "2026-12-08T00-00-00-000Z_s-pomp-legacy-src.jsonl");
        var journalLines = new[]
        {
            new JObject { ["type"] = "session", ["id"] = "s-pomp-legacy-src", ["cwd"] = relayWs }.ToString(Newtonsoft.Json.Formatting.None),
            new JObject
            {
                ["type"] = "custom_message",
                ["customType"] = "pomp-relay",
                ["details"] = new JObject
                {
                    ["kind"] = "result",
                    ["relayId"] = "relay-legacy-99",
                    ["target"] = new JObject { ["kind"] = "team", ["id"] = "t1" },
                    ["status"] = "done",
                    ["sessionId"] = "s-team-t1-target",
                },
            }.ToString(Newtonsoft.Json.Formatting.None),
        };
        File.WriteAllLines(journalPath, journalLines, new UTF8Encoding(false));
        var legacyView = new AgentRunHistory(relayData, relayWs, NullPompLogger.Instance).View();
        var resolvedLegacy = legacyView.Entries.Single(e => e.Id == legacyRunId);
        Check(resolvedLegacy.TargetSessionId == "s-team-t1-target",
            "Legacy relay-* entry must resolve TargetSessionId from sender journal pomp-relay result, got: " + (resolvedLegacy.TargetSessionId ?? "null"));

        // 6. UiHub state-delivered ChatReplayBegin/ChatReplayEnd wrap live transcript restores without polluting _transcript or detached replays.
        var liveHub = new UiHub(NullPompLogger.Instance);
        var liveReceived = new List<string>();
        var liveChannel = new RecordingUiChannel(liveReceived);
        liveHub.Attach(liveChannel);
        liveChannel.RaiseReady();
        liveHub.Post(UiMessageTypes.ChatReplayBegin, new ChatReplayBeginPayload { Truncated = false }, UiDelivery.State);
        liveHub.Post(UiMessageTypes.ChatTurnStarted, new ChatTurnStartedPayload { PromptId = "restored-1", Text = "hello" });
        liveHub.Post(UiMessageTypes.ChatTurnEnd, new ChatTurnEndPayload { PromptId = "restored-1", Status = "completed" });
        liveHub.Post(UiMessageTypes.ChatReplayEnd, new JObject(), UiDelivery.State);
        WaitForCount(liveReceived, 4);
        Check(liveHub.TranscriptCount == 2, "State-delivered replay markers must NOT be stored in UiHub._transcript (count=" + liveHub.TranscriptCount + ").");
        Check(liveReceived.SequenceEqual(new[] { UiMessageTypes.ChatReplayBegin, UiMessageTypes.ChatTurnStarted, UiMessageTypes.ChatTurnEnd, UiMessageTypes.ChatReplayEnd }),
            "Live ready channel must receive atomic ChatReplayBegin -> frames -> ChatReplayEnd, got: " + string.Join(", ", liveReceived));

        var detachedHub = new UiHub(NullPompLogger.Instance);
        detachedHub.Post(UiMessageTypes.ChatReplayBegin, new ChatReplayBeginPayload { Truncated = false }, UiDelivery.State);
        detachedHub.Post(UiMessageTypes.ChatTurnStarted, new ChatTurnStartedPayload { PromptId = "restored-1", Text = "hello" });
        detachedHub.Post(UiMessageTypes.ChatTurnEnd, new ChatTurnEndPayload { PromptId = "restored-1", Status = "completed" });
        detachedHub.Post(UiMessageTypes.ChatReplayEnd, new JObject(), UiDelivery.State);
        var detachedReceived = new List<string>();
        var detachedChannel = new RecordingUiChannel(detachedReceived);
        detachedHub.Attach(detachedChannel);
        detachedChannel.RaiseReady();
        WaitForCount(detachedReceived, 4);
        Check(detachedReceived.Count(t => t == UiMessageTypes.ChatReplayBegin) == 1 && detachedReceived.Count(t => t == UiMessageTypes.ChatReplayEnd) == 1,
            "Detached UiHub replay on UiReady must emit exactly one ChatReplayBegin/ChatReplayEnd pair, got: " + string.Join(", ", detachedReceived));

        ConversationIsolationChecks.Run(Path.Combine(root, "conversation-isolation"));

        Console.WriteLine("PASS: background session policy clamping, single-tab swap, unseen completion persistence across idle auto-reap, cap eviction, manual stop, partner close, relay target-session resolution, and atomic transcript replay markers.");
    }

    private static void WaitForCount(List<string> list, int expected)
    {
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (DateTime.UtcNow < deadline)
        {
            lock (list) if (list.Count >= expected) return;
            Thread.Sleep(10);
        }
    }

    private sealed class RecordingUiChannel : IUiChannel
    {
        private readonly List<string> types;
        public RecordingUiChannel(List<string> types) => this.types = types;
        public bool IsReady { get; private set; }
        public event EventHandler<UiMessage>? MessageReceived;
        public void RaiseReady()
        {
            IsReady = true;
            MessageReceived?.Invoke(this, new UiMessage(UiMessageTypes.UiReady, new JObject()));
        }
        public Task PostAsync(UiMessage message, CancellationToken cancellationToken = default)
        {
            lock (types) types.Add(message.Type);
            return Task.CompletedTask;
        }
    }
}
