using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace Pomp.Features.RemoteChannels
{
    // The contract between the remote channel hub (messenger side) and the conversation host (POMP side)
    // (docs/remote-channels.md "허브와 호스트"). PompConversationHost implements IRemoteChannelHost; tests use a fake.

    public static class RemoteTargetKind
    {
        public const string Main = "main";
        public const string Agent = "agent";
        public const string Team = "team";
    }

    /// <summary>Who a messenger room talks to: POMP's own conversation, one agent role or one team.</summary>
    public sealed class RemoteTarget
    {
        public string Kind { get; set; } = RemoteTargetKind.Main;

        /// <summary>The role or team id; null for main.</summary>
        public string? Id { get; set; }

        public bool SameAs(RemoteTarget? other) =>
            other != null && string.Equals(Kind, other.Kind, StringComparison.Ordinal) && string.Equals(Id ?? "", other.Id ?? "", StringComparison.Ordinal);

        public RemoteTarget Clone() => new RemoteTarget { Kind = Kind, Id = Id };
    }

    /// <summary>What a remote conversation may do (docs/remote-channels.md "권한").</summary>
    public static class RemoteAccess
    {
        /// <summary>Every tool approval is asked, whatever the chat's permission mode (승인 필요).</summary>
        public const string Ask = "ask";

        /// <summary>Tools that change files or run commands are refused, as in a read-only automation (읽기 전용).</summary>
        public const string ReadOnly = "readOnly";

        /// <summary>The conversation's own permission mode applies (POMP 설정 따름).</summary>
        public const string Mode = "mode";
    }

    /// <summary>One messenger message for one POMP conversation.</summary>
    public sealed class RemoteDelivery
    {
        /// <summary>The hub's id (ASCII, unique); every <see cref="RemoteDeliveryUpdate"/> carries it.</summary>
        public string Id { get; set; } = "";

        /// <summary>The workspace it is meant for; the host refuses it when that is not its workspace any more.</summary>
        public string Root { get; set; } = "";

        /// <summary>The conversation to continue; null, or one that no longer exists or has another partner, starts a new one.</summary>
        public string? SessionId { get; set; }

        public RemoteTarget Target { get; set; } = new RemoteTarget();

        /// <summary>The name a new conversation gets, e.g. "Telegram · 홍길동".</summary>
        public string Title { get; set; } = "";

        /// <summary>The messenger type id (telegram, discord, …) and the connector's name, shown on the conversation's tab.</summary>
        public string ChannelType { get; set; } = "";
        public string ChannelLabel { get; set; } = "";

        /// <summary>One of <see cref="RemoteAccess"/>.</summary>
        public string Access { get; set; } = RemoteAccess.Ask;

        /// <summary>The most tokens this message's run may use; null = no limit. Over it, the run is stopped.</summary>
        public long? TokenBudget { get; set; }

        /// <summary>The prompt: the hub's one-line context followed by the user's text.</summary>
        public string Text { get; set; } = "";

        /// <summary>Absolute paths of the files the user attached (already downloaded into POMP's inbox).</summary>
        public IReadOnlyList<string> Attachments { get; set; } = Array.Empty<string>();
    }

    public static class RemoteDeliveryStatus
    {
        /// <summary>Accepted into the conversation's queue.</summary>
        public const string Delivered = "delivered";
        public const string Working = "working";

        /// <summary>Held: the queue is paused, or the run waits for something the messenger cannot answer (Detail says what).</summary>
        public const string Waiting = "waiting";

        /// <summary>The run waits for an approval or question the messenger can answer (<see cref="RemoteDeliveryUpdate.Prompt"/>).</summary>
        public const string Prompt = "prompt";
        public const string Done = "done";
        public const string Failed = "failed";
        public const string Stopped = "stopped";
    }

    /// <summary>Progress of one delivery, raised by the host whenever it changes (never twice in a row with the same content).</summary>
    public sealed class RemoteDeliveryUpdate
    {
        public string DeliveryId { get; set; } = "";

        /// <summary>One of <see cref="RemoteDeliveryStatus"/>.</summary>
        public string Status { get; set; } = RemoteDeliveryStatus.Delivered;

        public string? SessionId { get; set; }

        /// <summary>Short reason or progress text in Korean or English as the UI language (queue paused, budget reached, …); never a secret.</summary>
        public string? Detail { get; set; }

        /// <summary>Status <see cref="RemoteDeliveryStatus.Prompt"/>: what is asked.</summary>
        public RemotePrompt? Prompt { get; set; }

        /// <summary>Status <see cref="RemoteDeliveryStatus.Done"/>: the final answer (Markdown).</summary>
        public string? Text { get; set; }

        /// <summary>The answer was cut to the relay limit; the full text is in VS.</summary>
        public bool Truncated { get; set; }

        /// <summary>Status <see cref="RemoteDeliveryStatus.Failed"/>: why.</summary>
        public string? Error { get; set; }

        /// <summary>Tokens the run used so far (input + output of every model call it made).</summary>
        public long Tokens { get; set; }

        public bool Terminal =>
            Status == RemoteDeliveryStatus.Done || Status == RemoteDeliveryStatus.Failed || Status == RemoteDeliveryStatus.Stopped;
    }

    public static class RemotePromptKind
    {
        /// <summary>A tool approval: options <c>allow</c> and <c>deny</c>.</summary>
        public const string Approval = "approval";

        /// <summary>A choice: options are the choices, ids as the host gave them.</summary>
        public const string Select = "select";

        /// <summary>A yes/no question: options <c>yes</c> and <c>no</c>.</summary>
        public const string Confirm = "confirm";

        /// <summary>A free-text question: no options; the answer is the user's text.</summary>
        public const string Input = "input";
    }

    public sealed class RemotePromptOption
    {
        public string Id { get; set; } = "";
        public string Label { get; set; } = "";

        /// <summary>default, primary or danger.</summary>
        public string Style { get; set; } = "default";
    }

    /// <summary>An approval or question a remote conversation waits for.</summary>
    public sealed class RemotePrompt
    {
        /// <summary>The host's id of what is asked (approval id or dialog id); stable while it waits.</summary>
        public string Id { get; set; } = "";

        /// <summary>One of <see cref="RemotePromptKind"/>.</summary>
        public string Kind { get; set; } = RemotePromptKind.Approval;

        /// <summary>The question or the tool's title, e.g. "Run command".</summary>
        public string Title { get; set; } = "";

        /// <summary>Plain text: the command, target path or a diff excerpt, at most 1500 characters.</summary>
        public string? Detail { get; set; }

        public IReadOnlyList<RemotePromptOption> Options { get; set; } = Array.Empty<RemotePromptOption>();
    }

    public sealed class RemoteSessionStatus
    {
        public string SessionId { get; set; } = "";
        public string? Title { get; set; }
        public RemoteTarget Target { get; set; } = new RemoteTarget();
        public bool Running { get; set; }

        /// <summary>An approval or question waits in it.</summary>
        public bool Waiting { get; set; }

        /// <summary>Messages queued behind the current one.</summary>
        public int Queued { get; set; }

        /// <summary>Its queue is paused (after a stop or a failure); nothing queued runs until it is resumed (<see cref="IRemoteChannelHost.ResumeAsync"/>).</summary>
        public bool Paused { get; set; }

        /// <summary>The model as "provider/id", or null before the engine started.</summary>
        public string? Model { get; set; }
    }

    public sealed class RemoteSessionSummary
    {
        public string SessionId { get; set; } = "";
        public string? Title { get; set; }
        public DateTimeOffset? Modified { get; set; }
    }

    /// <summary>An agent role or team a room can talk to.</summary>
    public sealed class RemoteTargetInfo
    {
        public RemoteTarget Target { get; set; } = new RemoteTarget();
        public string Title { get; set; } = "";
    }

    /// <summary>A conversation a messenger room is mapped to, for its tab badge.</summary>
    public sealed class RemoteSessionMark
    {
        public string SessionId { get; set; } = "";
        public string ChannelType { get; set; } = "";
        public string ChannelLabel { get; set; } = "";
    }

    /// <summary>A refusal the messenger user should read (no secrets, no stack traces).</summary>
    public sealed class RemoteChannelException : Exception
    {
        public RemoteChannelException(string message)
            : base(message)
        {
        }
    }

    /// <summary>POMP as the remote channel hub sees it; implemented by PompConversationHost. Members are thread-safe.</summary>
    public interface IRemoteChannelHost
    {
        /// <summary>The workspace this window has open, or null while it has none.</summary>
        string? WorkspaceRoot { get; }

        /// <summary>Raised after <see cref="WorkspaceRoot"/> changed.</summary>
        event EventHandler? WorkspaceChanged;

        /// <summary>A short name of this window (its solution), shown where another window holds a connector's lease.</summary>
        string WindowLabel { get; }

        /// <summary>
        /// Opens or reuses the conversation and queues the message in it with the delivery's access and budget. Returns the
        /// conversation's id; progress follows on <see cref="DeliveryChanged"/>. Throws <see cref="RemoteChannelException"/>
        /// with a user-facing reason when it cannot (no models, the workspace changed, …).
        /// </summary>
        Task<string> DeliverAsync(RemoteDelivery delivery, CancellationToken cancellationToken);

        event EventHandler<RemoteDeliveryUpdate>? DeliveryChanged;

        /// <summary>
        /// Answers what a delivery waits for: an option id (approval allow/deny, a select choice, confirm yes/no) or, for input,
        /// the text. Null when taken; else why not ("stale" when it was already answered, e.g. in VS).
        /// </summary>
        string? AnswerPrompt(string deliveryId, string promptId, string answer);

        /// <summary>Stops the conversation's running reply; false when nothing ran.</summary>
        Task<bool> StopAsync(string root, string sessionId, CancellationToken cancellationToken);

        /// <summary>The conversation's state, or null when it does not exist.</summary>
        RemoteSessionStatus? Status(string root, string sessionId);

        /// <summary>The most recently used conversations with that partner, newest first.</summary>
        IReadOnlyList<RemoteSessionSummary> RecentSessions(string root, RemoteTarget target, int limit);

        /// <summary>The agent roles and teams of the workspace.</summary>
        IReadOnlyList<RemoteTargetInfo> Targets(string root);

        /// <summary>Models that can be chosen, as "provider/id". Waits for the engine's list when it is not loaded yet (bounded by the token).</summary>
        Task<IReadOnlyList<string>> ModelsAsync(string root, CancellationToken cancellationToken);

        /// <summary>Resumes the conversation's paused queue; false when it was not paused or does not exist.</summary>
        Task<bool> ResumeAsync(string root, string sessionId, CancellationToken cancellationToken);

        /// <summary>Switches the conversation's model; null when done, else why not.</summary>
        Task<string?> SetModelAsync(string root, string sessionId, string model, CancellationToken cancellationToken);

        /// <summary>The conversations messenger rooms are mapped to, for their tab badges; replaces the previous marks of that root.</summary>
        void MarkRemoteSessions(string root, IReadOnlyList<RemoteSessionMark> sessions);

        /// <summary>Posts a host → page message (remote/state).</summary>
        void PostToPage(string type, JObject payload);

        /// <summary>A short notice in the chat the user is looking at (pairing done, a connector failed).</summary>
        void Notify(string level, string text);
    }
}
