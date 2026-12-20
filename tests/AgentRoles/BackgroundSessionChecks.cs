using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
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

        Console.WriteLine("PASS: background session policy clamping, single-tab swap, unseen completion persistence across idle auto-reap, cap eviction, manual stop, and partner close.");
    }
}
