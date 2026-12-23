using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Pomp.Diagnostics;
using Pomp.Features;
using Pomp.Hosting;
using Pomp.Ui;

internal static class RecipientChecks
{
    private const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance;

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    internal static void Run(string parent)
    {
        var root = Directory.CreateDirectory(Path.Combine(parent, "recipients")).FullName;
        var host = new OfflineKnowledgeHost(root, Path.Combine(parent, "recipient-data")) { LiveBuffers = new Dictionary<string, string>() };
        using var session = host.Session(new PompSessionOptions { UserHome = Directory.CreateDirectory(Path.Combine(parent, "recipient-home")).FullName });
        host.Open(session, "recipients");
        var type = typeof(PompSession);
        var partner = new ConversationPartnerPayload { Kind = "team", Id = "red" };
        type.GetField("_partner", Private)!.SetValue(session, partner);
        var source = Path.Combine(root, "source.cs");
        File.WriteAllText(source, "first();\nsecond();");
        var reference = Path.Combine(root, "notes.txt");
        File.WriteAllText(reference, "context");
        var files = new List<ChatAttachment>
        {
            new ChatAttachment { Path = source, Kind = "range", Range = new WorkRange
            {
                StartLine = 1, EndLine = 1, EndColumn = 6, Label = "second", Fingerprint = WorkRange.Hash("second"),
            } },
        };
        var body = PromptDisplay.ValidateRequestFiles(files) + "\n\n" + PromptDisplay.AttachmentsHeader(false) + "\n- " + reference + "\n\nreview";
        Task Prepare(string text, object? exchange = null) =>
            (Task)type.GetMethod("PrepareReplayAsync", Private)!.Invoke(session, new object?[] { text, root, CancellationToken.None, exchange })!;
        ChatSendPayload Retry(string text, object? exchange = null)
        {
            var task = Prepare(text, exchange);
            task.GetAwaiter().GetResult();
            var replay = task.GetType().GetProperty("Result")!.GetValue(task)!;
            Check((string?)replay.GetType().GetField("Text")!.GetValue(replay) == body, "Retry included an archived dispatch brief or changed the stored body.");
            return (ChatSendPayload)replay.GetType().GetMethod("RetrySend")!.Invoke(replay, null)!;
        }
        var main = Retry(body);
        var team = Retry("<!-- pomp-team:red -->old worker addresses<!-- /pomp-team -->\n\n" + body);
        Check(main.Main == true && main.Team == null && team.Main != true && team.Team == "red",
            "A main-only message and a team message on the same tab must retry to different recipients.");
        var rejected = false;
        try { Prepare("<!-- pomp-team:blue -->foreign<!-- /pomp-team -->\n\n" + body).GetAwaiter().GetResult(); }
        catch (InvalidOperationException) { rejected = true; }
        Check(rejected, "Retry silently redirected a different team's message.");

        // Old ACP journals recorded a team as an agent with the same id. A standalone load and a
        // subsequent branch must agree on both the recipient and the original two kinds of files.
        body = PromptDisplay.ReadOnlyRequest(body) + "\n\n<team_knowledge>Notes for @other</team_knowledge>";
        var review = Retry("<!-- pomp-team:red -->routing<!-- /pomp-team -->\n\n" + body);
        Check(review.ReadOnly && review.Text == "review" && review.Team == "red" && !main.ReadOnly &&
            !PromptDisplay.IsReadOnlyRequest("explain <pomp_read_only>code</pomp_read_only>"),
            "Team notes hid the review policy, leaked into the text, or changed the next turn.");
        var record = new JObject
        {
            ["relayId"] = "acp-turn", ["target"] = new JObject { ["kind"] = "agent", ["id"] = "red" },
            ["parts"] = new JArray(new JObject { ["role"] = "user", ["text"] = body }),
        };
        var exchange = type.GetMethod("ReadAcpExchange", Private)!.Invoke(session, new object[] { record })!;
        var bubble = ((IList)exchange.GetType().GetField("Messages", Private)!.GetValue(exchange)!)[0]!;
        var restored = (ChatTurnStartedPayload)type.GetMethod("AcpReplayTurn", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, new[] { bubble, root })!;
        var acp = Retry(body, exchange);
        Check(restored.ReadOnly && acp.ReadOnly && restored.Team == "red" && restored.Main != true && restored.Text == "review" && restored.Attachments?.Single().Path == reference &&
            restored.RequestFiles?.Single().Range?.StartLine == 1 && acp.Team == "red" && acp.Main != true && acp.RequestFiles?.Single().Range?.EndColumn == 6,
            "Restored ACP requests lost their team, reference attachment or exact range.");

        var queue = (IList)type.GetField("_chatQueue", Private)!.GetValue(session)!;
        var queued = type.GetNestedType("QueuedChat", BindingFlags.NonPublic)!;
        var inbound = type.GetNestedType("InboundRelay", BindingFlags.NonPublic)!;
        var item = Activator.CreateInstance(queued, nonPublic: true)!;
        queued.GetProperty("Id")!.SetValue(item, "waiting");
        queued.GetProperty("Send")!.SetValue(item, new ChatSendPayload { Text = "review", RequestFiles = files });
        queue.Add(item);
        ChatQueueItemPayload Waiting() => ((ChatQueueStatePayload)type.GetMethod("QueueView", Private)!.Invoke(session, null)!).Items.Single();
        queued.GetProperty("Partner")!.SetValue(item, partner);
        Check(!Waiting().CanSteer && Waiting().Team == "red", "Send Now bypassed a captured team recipient.");
        queued.GetProperty("Partner")!.SetValue(item, new ConversationPartnerPayload { Kind = "agent", Id = "reader" });
        Check(!Waiting().CanSteer && Waiting().Agent == "reader", "Send Now bypassed a captured agent recipient.");
        var current = new ConversationPartnerPayload { Kind = "agent", Id = "pomp" };
        type.GetField("_partner", Private)!.SetValue(session, current);
        type.GetField("_partnerSession", Private)!.SetValue(session, "recipients");
        type.GetField("_queueSession", Private)!.SetValue(session, "recipients");
        var info = (SessionInfoPayload)type.GetField("_info", Private)!.GetValue(session)!;
        info.SessionId = "recipients";
        Check(!Waiting().CanSteer, "An agent tab accepted a different agent's queue item.");
        var local = new ChatSendPayload { Text = "/steer review" };
        queued.GetProperty("Send")!.SetValue(item, local);
        queued.GetProperty("Partner")!.SetValue(item, type.GetMethod("DefaultPartner", Private)!.Invoke(session, new object[] { local }));
        Check(Waiting().CanSteer, "The default POMP tab cannot steer its own queued message.");
        info.SessionId = "different";
        Check(!Waiting().CanSteer, "The same agent in a different session accepted a stale queue.");
        info.SessionId = "recipients";
        local.Text = "/context";
        Check(!Waiting().CanSteer, "An engine slash command can be steered.");
        local.Text = "review";
        local.Agent = "reader";
        Check(!Waiting().CanSteer, "An explicit destination can be bypassed by Send Now.");
        queued.GetProperty("Send")!.SetValue(item, new ChatSendPayload { Text = "review", RequestFiles = files });
        queued.GetProperty("Partner")!.SetValue(item, null);
        queued.GetProperty("Relay")!.SetValue(item, Activator.CreateInstance(inbound, new object[] { new PartnerRelay { Id = "relay", Target = partner } }));
        Check(!Waiting().CanSteer, "Send Now offered a relayed message to an unrelated run.");
        ((Task)type.GetMethod("SteerQueuedAsync", Private)!.Invoke(session, new object[] { "steer", "waiting" })!).GetAwaiter().GetResult();
        Check(Waiting().RequestFiles?.Single().Range?.Fingerprint == WorkRange.Hash("second"), "A rejected relay steer consumed or changed the queue item.");

        queued.GetProperty("Relay")!.SetValue(item, null);
        var snapshot = new EditorContextResult("<vs_context>private editor snapshot</vs_context>", null);
        var captured = new ChatSendPayload { Text = "review", IncludeEditorContext = true, CapturedEditorContext = snapshot };
        var copy = (ChatSendPayload)type.GetMethod("CopySend", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, new object[] { captured })!;
        queued.GetProperty("Send")!.SetValue(item, copy);
        int Bytes() => (int)type.GetMethod("QueueBytes", Private)!.Invoke(session, null)!;
        var capturedBytes = Bytes();
        var delivery = (Task<EditorContextResult?>)type.GetMethod("DeliveryEditorContextAsync", Private)!.Invoke(session, new object[] { copy, CancellationToken.None })!;
        Check(Waiting().CanSteer && delivery.GetAwaiter().GetResult()?.Text == snapshot.Text &&
            !Pomp.Json.PompJson.Serialize(Waiting()).Contains("private editor snapshot"), "Steering lost or exposed the frozen editor snapshot.");
        copy.ReadOnly = true;
        Check(!Waiting().CanSteer, "A read-only request can be steered into an unrestricted running turn.");
        copy.ReadOnly = false;
        copy.CapturedEditorContext = null;
        Check(capturedBytes >= Bytes() + System.Text.Encoding.UTF8.GetByteCount(snapshot.Text),
            "The queue size limit ignored private editor snapshots.");

        var runs = new AgentRunHistory(host.DataDirectory, root, NullPompLogger.Instance);
        var direct = new ChatSendPayload { AgentInstance = "child-1", Text = "review", RequestFiles = files, Attachments = team.Attachments };
        runs.RecordAcceptedDirect("source", "accepted", direct);
        var entry = runs.View().Entries.Single();
        var rerun = runs.Command(new AgentsHistoryCommandPayload { Action = "rerun", Id = entry.Id });
        Check(entry.Status == "completed" && entry.EndedAt != null && rerun.SessionId == "source" && rerun.Target.Kind == "dm" &&
            rerun.Target.Id == "child-1" && rerun.RequestFiles?.Single().Range?.EndColumn == 6 && rerun.Attachments?.Single().Path == reference,
            "An accepted child message stayed running or lost its session, recipient, target or attachment on rerun.");
        var capturedId = runs.Begin("source", entry.Target, "explain", readOnly: true, editorContext: snapshot);
        var rerunCaptured = new AgentsHistoryCommandPayload { Action = "rerun", Id = capturedId };
        runs.End(capturedId, "completed");
        Check(runs.Command(rerunCaptured).CapturedEditorContext?.Text == snapshot.Text &&
            !Pomp.Json.PompJson.Serialize(runs.View()).Contains("private editor snapshot"),
            "A live rerun lost its original editor context or exposed it to history UI.");
        var reopened = new AgentRunHistory(host.DataDirectory, root, NullPompLogger.Instance);
        rejected = false;
        try { reopened.Command(rerunCaptured); }
        catch (InvalidOperationException) { rejected = true; }
        Check(rejected && reopened.View().Entries.First().HasEditorContext,
            "A reopened workspace silently reused editor text or sent the request unscoped.");
        Console.WriteLine("PASS: native and ACP retry recipients, queue isolation and direct delivery history.");
    }
}
