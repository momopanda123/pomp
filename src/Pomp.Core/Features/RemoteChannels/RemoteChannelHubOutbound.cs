using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Pomp.Diagnostics;

namespace Pomp.Features.RemoteChannels
{
    // Outbound (docs/remote-channels.md "능력과 폴백", "메시지 처리" 9–10): the status message, prompts and the final answer of each delivery.
    public sealed partial class RemoteChannelHub
    {
        private static readonly TimeSpan EditSpacing = TimeSpan.FromSeconds(3);
        private static readonly TimeSpan WorkingRefresh = TimeSpan.FromSeconds(10);
        internal const int MaxAnswerChunks = 4;
        internal const int MaxPromptButtons = 8;

        private sealed class PromptAnswer
        {
            public PromptAnswer(string id, string label, string style)
            {
                Id = id;
                Label = label;
                Style = style;
            }

            public string Id { get; }
            public string Label { get; }
            public string Style { get; }
        }

        /// <summary>A prompt shown in a room; its token is in the button ids (p:&lt;token&gt;:&lt;index&gt;).</summary>
        private sealed class PendingPrompt
        {
            public string Token { get; set; } = "";
            public string ConnectorId { get; set; } = "";
            public string RoomId { get; set; } = "";
            public string? ThreadId { get; set; }
            public string DeliveryId { get; set; } = "";
            public RemotePrompt Prompt { get; set; } = new RemotePrompt();
            public IReadOnlyList<PromptAnswer> Answers { get; set; } = Array.Empty<PromptAnswer>();
            public string Header { get; set; } = "";
            public string? MessageId { get; set; }
            public string? ReplyTo { get; set; }
            public DateTimeOffset Created { get; set; }
            /// <summary>Answered here, elsewhere, or no longer asked; guarded by the instance.</summary>
            public bool Resolved { get; set; }
        }

        private sealed class DeliveryTrack
        {
            public DeliveryTrack(string id, Runtime runtime, ChannelInbound origin, string targetTitle, DateTimeOffset started, IPompLogger logger)
            {
                Id = id;
                Runtime = runtime;
                RoomId = origin.RoomId;
                ThreadId = origin.ThreadId;
                ReplyTo = string.IsNullOrEmpty(origin.MessageId) ? null : origin.MessageId;
                TargetTitle = targetTitle;
                Started = started;
                Queue = new RemoteSerialQueue(logger);
            }

            public string Id { get; }
            public Runtime Runtime { get; }
            public string RoomId { get; }
            public string? ThreadId { get; }
            public string? ReplyTo { get; }
            public string TargetTitle { get; }
            public DateTimeOffset Started { get; }
            public RemoteSerialQueue Queue { get; }
            /// <summary>The workspace it went to and the room's command prefix ("/" or "!"), for the /resume hint.</summary>
            public string Root { get; set; } = "";
            public string Prefix { get; set; } = "/";

            /// <summary>True once the receipt was sent (updates wait for it); false when the delivery was dropped.</summary>
            public TaskCompletionSource<bool> Ready { get; } = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            public CancellationTokenSource Life { get; } = new CancellationTokenSource();

            // Touched only on Queue (after Ready).
            public string? SessionId { get; set; }
            public string? StatusMessageId { get; set; }
            public string? LastStatusText { get; set; }
            public string? PendingStatusText { get; set; }
            public DateTimeOffset LastEditAt { get; set; }
            public bool FlushScheduled { get; set; }
            public bool TickScheduled { get; set; }
            public string LastStatus { get; set; } = RemoteDeliveryStatus.Delivered;
            public string? LastWaitingDetail { get; set; }
            public PendingPrompt? Prompt { get; set; }
            public bool Finished { get; set; }

            public void Drop()
            {
                Ready.TrySetResult(false);
                Life.Cancel();
            }
        }

        private void DropTrack(DeliveryTrack track)
        {
            _tracks.TryRemove(track.Id, out _);
            track.Drop();
        }

        private void OnDeliveryChanged(object? sender, RemoteDeliveryUpdate update)
        {
            if (update == null || !_tracks.TryGetValue(update.DeliveryId, out var track)) return;
            track.Queue.Enqueue(() => ApplyUpdateAsync(track, update));
        }

        private static int Seconds(TimeSpan span) => Math.Max(0, (int)Math.Round(span.TotalSeconds));

        private async Task ApplyUpdateAsync(DeliveryTrack track, RemoteDeliveryUpdate update)
        {
            if (!await track.Ready.Task.ConfigureAwait(false) || track.Finished) return;
            var rt = track.Runtime;
            var caps = Caps(rt);
            var elapsed = Seconds(_clock() - track.Started);

            var shown = track.Prompt;
            if (shown != null && (update.Status != RemoteDeliveryStatus.Prompt || update.Prompt == null || update.Prompt.Id != shown.Prompt.Id))
            {
                track.Prompt = null;
                await ResolveElsewhereAsync(rt, shown).ConfigureAwait(false);
            }

            track.LastStatus = update.Status;
            switch (update.Status)
            {
                case RemoteDeliveryStatus.Working:
                    await SetStatusAsync(track, RemoteChannelTexts.Working(elapsed), false).ConfigureAwait(false);
                    if (caps.Edit) ScheduleTick(track);
                    break;
                case RemoteDeliveryStatus.Waiting:
                {
                    var waiting = RemoteChannelTexts.Waiting(update.Detail);
                    if (IsPaused(track)) waiting += " · " + RemoteChannelTexts.PausedHint(track.Prefix);
                    await SetStatusAsync(track, waiting, false).ConfigureAwait(false);
                    if ((!caps.Edit || track.StatusMessageId == null) && !string.IsNullOrWhiteSpace(update.Detail) && update.Detail != track.LastWaitingDetail)
                    {
                        track.LastWaitingDetail = update.Detail;
                        await SendAsync(rt, track.RoomId, track.ThreadId, waiting, track.ReplyTo).ConfigureAwait(false);
                    }
                    break;
                }
                case RemoteDeliveryStatus.Prompt:
                    if (update.Prompt != null && track.Prompt == null) await PresentPromptAsync(track, update.Prompt).ConfigureAwait(false);
                    await SetStatusAsync(track, update.Prompt?.Kind == RemotePromptKind.Approval ? RemoteChannelTexts.WaitingApproval : RemoteChannelTexts.WaitingAnswer, false).ConfigureAwait(false);
                    break;
                case RemoteDeliveryStatus.Done:
                    await SetStatusAsync(track, RemoteChannelTexts.Done(elapsed), true).ConfigureAwait(false);
                    await SendAnswerAsync(track, update).ConfigureAwait(false);
                    break;
                case RemoteDeliveryStatus.Failed:
                case RemoteDeliveryStatus.Stopped:
                {
                    var text = update.Status == RemoteDeliveryStatus.Failed
                        ? RemoteChannelTexts.Failed(update.Error ?? update.Detail)
                        : RemoteChannelTexts.Stopped(update.Detail);
                    var edited = caps.Edit && track.StatusMessageId != null;
                    await SetStatusAsync(track, text, true).ConfigureAwait(false);
                    if (!edited) await SendAsync(rt, track.RoomId, track.ThreadId, text, track.ReplyTo).ConfigureAwait(false);
                    break;
                }
            }

            if (update.Terminal)
            {
                track.Finished = true;
                AddTokens(rt.Id, update.Tokens);
                _tracks.TryRemove(track.Id, out _);
                track.Life.Cancel();
                foreach (var pending in _prompts.Values.Where(p => p.DeliveryId == track.Id).ToList())
                {
                    lock (pending) pending.Resolved = true;
                    _prompts.TryRemove(pending.Token, out _);
                }
            }
        }

        /// <summary>The delivery waits because its conversation's queue is paused (only /resume or VS moves it on).</summary>
        private bool IsPaused(DeliveryTrack track)
        {
            if (string.IsNullOrEmpty(track.SessionId) || string.IsNullOrEmpty(track.Root)) return false;
            try
            {
                return _host.Status(track.Root, track.SessionId!)?.Paused == true;
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                _logger.Debug("Remote channels: status not read (" + ex.GetType().Name + ").");
                return false;
            }
        }

        /// <summary>Edits the status message: at most every 3 s (the latest text follows), a final state at once.</summary>
        private async Task SetStatusAsync(DeliveryTrack track, string text, bool final)
        {
            if (!Caps(track.Runtime).Edit || track.StatusMessageId == null) return;
            if (text == track.LastStatusText)
            {
                track.PendingStatusText = null;
                return;
            }
            var since = _clock() - track.LastEditAt;
            if (!final && since < EditSpacing)
            {
                track.PendingStatusText = text;
                if (track.FlushScheduled) return;
                track.FlushScheduled = true;
                var wait = EditSpacing - since;
                if (wait < TimeSpan.Zero) wait = TimeSpan.Zero;
                if (wait > EditSpacing) wait = EditSpacing;
                _ = Task.Delay(wait, track.Life.Token).ContinueWith(t =>
                {
                    if (!t.IsCanceled) track.Queue.Enqueue(() => FlushStatusAsync(track));
                }, TaskScheduler.Default);
                return;
            }
            track.PendingStatusText = null;
            await EditStatusAsync(track, text).ConfigureAwait(false);
        }

        private async Task FlushStatusAsync(DeliveryTrack track)
        {
            track.FlushScheduled = false;
            var text = track.PendingStatusText;
            if (track.Finished || text == null) return;
            track.PendingStatusText = null;
            await EditStatusAsync(track, text).ConfigureAwait(false);
        }

        private async Task EditStatusAsync(DeliveryTrack track, string text)
        {
            track.LastStatusText = text;
            track.LastEditAt = _clock();
            await EditAsync(track.Runtime, track.StatusMessageId!, track.RoomId, track.ThreadId, RemoteChannelRenderer.Escape(text, Caps(track.Runtime).Markup), null).ConfigureAwait(false);
        }

        /// <summary>While working, refreshes the elapsed seconds now and then even when the host reports nothing new.</summary>
        private void ScheduleTick(DeliveryTrack track)
        {
            if (track.TickScheduled) return;
            track.TickScheduled = true;
            _ = Task.Delay(WorkingRefresh, track.Life.Token).ContinueWith(t =>
            {
                if (t.IsCanceled) return;
                track.Queue.Enqueue(async () =>
                {
                    track.TickScheduled = false;
                    if (track.Finished || track.LastStatus != RemoteDeliveryStatus.Working) return;
                    await SetStatusAsync(track, RemoteChannelTexts.Working(Seconds(_clock() - track.Started)), false).ConfigureAwait(false);
                    ScheduleTick(track);
                });
            }, TaskScheduler.Default);
        }

        // Prompts

        private static IReadOnlyList<PromptAnswer> AnswersOf(RemotePrompt prompt)
        {
            switch (prompt.Kind)
            {
                case RemotePromptKind.Approval:
                    return new[]
                    {
                        new PromptAnswer("allow", RemoteChannelTexts.Allow, "primary"),
                        new PromptAnswer("deny", RemoteChannelTexts.Deny, "danger"),
                    };
                case RemotePromptKind.Confirm:
                    return new[]
                    {
                        new PromptAnswer("yes", RemoteChannelTexts.Yes, "primary"),
                        new PromptAnswer("no", RemoteChannelTexts.No, "default"),
                    };
                case RemotePromptKind.Select:
                    return prompt.Options.Select(o => new PromptAnswer(o.Id, string.IsNullOrWhiteSpace(o.Label) ? o.Id : o.Label, string.IsNullOrEmpty(o.Style) ? "default" : o.Style)).ToList();
                default:
                    return Array.Empty<PromptAnswer>();
            }
        }

        private async Task PresentPromptAsync(DeliveryTrack track, RemotePrompt prompt)
        {
            var rt = track.Runtime;
            var caps = Caps(rt);
            string token;
            do token = RemoteJson.RandomBase32(10, upper: true);
            while (_prompts.ContainsKey(token));
            var answers = AnswersOf(prompt);
            var pending = new PendingPrompt
            {
                Token = token,
                ConnectorId = rt.Id,
                RoomId = track.RoomId,
                ThreadId = track.ThreadId,
                DeliveryId = track.Id,
                Prompt = prompt,
                Answers = answers,
                Header = prompt.Kind == RemotePromptKind.Approval ? RemoteChannelTexts.ApprovalHeader(prompt.Title) : RemoteChannelTexts.QuestionHeader(prompt.Title),
                ReplyTo = track.ReplyTo,
                Created = _clock(),
            };
            track.Prompt = pending;
            _prompts[token] = pending;
            var buttons = answers.Select((a, i) => new ChannelButton { Id = "p:" + token + ":" + i.ToString(CultureInfo.InvariantCulture), Label = a.Label, Style = a.Style }).ToList();

            IRemoteChannelAdapter? adapter;
            lock (_gate) adapter = rt.Adapter;
            if (adapter == null) return;
            if (caps.Approvals && answers.Count > 0)
            {
                try
                {
                    pending.MessageId = await adapter.AskAsync(new ChannelPrompt
                    {
                        RoomId = track.RoomId,
                        ThreadId = track.ThreadId,
                        PromptId = token,
                        Title = prompt.Title,
                        Detail = prompt.Detail,
                        Options = buttons,
                    }, _life.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (!(ex is OutOfMemoryException))
                {
                    _logger.Warn("Remote channels: " + rt.Id + " ask failed: " + Scrub(ex.Message, rt.Secrets));
                }
                return;
            }
            var useButtons = caps.Buttons && answers.Count > 0 && answers.Count <= MaxPromptButtons;
            var text = PromptText(pending, useButtons, caps);
            pending.MessageId = await SendAsync(rt, track.RoomId, track.ThreadId, text, track.ReplyTo, useButtons ? buttons : null, rendered: true).ConfigureAwait(false);
        }

        /// <summary>The prompt as one message in the adapter's markup, fitted to its length.</summary>
        private static string PromptText(PendingPrompt pending, bool withButtons, ChannelCapabilities caps)
        {
            var markup = caps.Markup;
            var instructions = new StringBuilder();
            if (!withButtons)
            {
                switch (pending.Prompt.Kind)
                {
                    case RemotePromptKind.Approval:
                        instructions.Append(RemoteChannelTexts.ApprovalInstructions);
                        break;
                    case RemotePromptKind.Confirm:
                        instructions.Append(RemoteChannelTexts.ConfirmInstructions);
                        break;
                    case RemotePromptKind.Select:
                        for (var i = 0; i < pending.Answers.Count; i++) instructions.Append(i + 1).Append(". ").Append(pending.Answers[i].Label).Append('\n');
                        instructions.Append(RemoteChannelTexts.SelectInstructions);
                        break;
                    default:
                        instructions.Append(RemoteChannelTexts.InputInstructions);
                        break;
                }
            }
            var detail = (pending.Prompt.Detail ?? "").Replace("\r\n", "\n").Trim();
            var max = Math.Max(64, caps.MaxMessageLength);
            for (var attempt = 0; ; attempt++)
            {
                var text = RemoteChannelRenderer.Escape(pending.Header, markup);
                if (detail.Length > 0)
                {
                    text += markup == ChannelMarkup.Plain
                        ? "\n\n" + detail
                        : "\n" + RemoteChannelRenderer.Render("```\n" + detail.Replace("```", "'''") + "\n```", markup);
                }
                if (instructions.Length > 0) text += "\n\n" + RemoteChannelRenderer.Escape(instructions.ToString(), markup);
                if (text.Length <= max || detail.Length == 0 || attempt >= 3) return text.Length <= max ? text : RemoteChannelRenderer.Fit(text, max, markup);
                var cut = Math.Max(0, detail.Length - (text.Length - max) - 16);
                detail = cut == 0 ? "" : detail.Substring(0, cut) + "…";
            }
        }

        /// <summary>
        /// The prompt a text message in this room and thread answers: strictly the same (connector, room, thread), so text in one thread
        /// never answers an approval asked in another (a room without threads has thread null).
        /// </summary>
        private PendingPrompt? FindPendingPrompt(Runtime rt, ChannelInbound m)
        {
            var thread = string.IsNullOrEmpty(m.ThreadId) ? null : m.ThreadId;
            return _prompts.Values
                .Where(p => p.ConnectorId == rt.Id && p.RoomId == m.RoomId && (string.IsNullOrEmpty(p.ThreadId) ? null : p.ThreadId) == thread && !p.Resolved)
                .OrderByDescending(p => p.Created)
                .FirstOrDefault();
        }

        private static readonly string[] AllowWords = { "1", "허용", "allow", "y", "yes" };
        private static readonly string[] DenyWords = { "2", "거부", "deny", "n", "no" };
        private static readonly string[] YesWords = { "1", "예", "네", "yes", "y" };
        private static readonly string[] NoWords = { "2", "아니요", "아니오", "no", "n" };

        private static PromptAnswer? MatchText(PendingPrompt pending, string text)
        {
            var word = text.Trim().TrimEnd('.', '!').ToLowerInvariant();
            var answers = pending.Answers;
            // The label itself counts too: it is in the POMP language.
            bool Says(string[] words, PromptAnswer answer) => words.Contains(word) || string.Equals(answer.Label, word, StringComparison.CurrentCultureIgnoreCase);
            switch (pending.Prompt.Kind)
            {
                case RemotePromptKind.Approval:
                    return Says(AllowWords, answers[0]) ? answers[0] : Says(DenyWords, answers[1]) ? answers[1] : null;
                case RemotePromptKind.Confirm:
                    return Says(YesWords, answers[0]) ? answers[0] : Says(NoWords, answers[1]) ? answers[1] : null;
                case RemotePromptKind.Select:
                    if (int.TryParse(word, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) && number >= 1 && number <= answers.Count) return answers[number - 1];
                    return answers.FirstOrDefault(a => string.Equals(a.Label, text.Trim(), StringComparison.OrdinalIgnoreCase))
                        ?? answers.FirstOrDefault(a => string.Equals(a.Id, text.Trim(), StringComparison.OrdinalIgnoreCase));
                default:
                    return text.Trim().Length == 0 ? null : new PromptAnswer(text.Trim(), RemoteChannelActivity.Clip(text) ?? "", "default");
            }
        }

        private async Task AnswerByTextAsync(Runtime rt, ChannelInbound m, PendingPrompt pending, string text)
        {
            var answer = MatchText(pending, text);
            if (answer == null)
            {
                var hint = pending.Prompt.Kind == RemotePromptKind.Approval ? RemoteChannelTexts.ApprovalInstructions
                    : pending.Prompt.Kind == RemotePromptKind.Confirm ? RemoteChannelTexts.ConfirmInstructions
                    : RemoteChannelTexts.SelectInstructions;
                await ReplyAsync(rt, m, hint).ConfigureAwait(false);
                return;
            }
            await AnswerPromptAsync(rt, pending, answer, m).ConfigureAwait(false);
        }

        private async Task HandleActionAsync(Runtime rt, ChannelInbound m)
        {
            var id = m.ActionId ?? "";
            var parts = id.Split(':');
            if (parts.Length != 3 || parts[0] != "p" || !int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var index)) return;
            if (!_prompts.TryGetValue(parts[1], out var pending) || pending.ConnectorId != rt.Id || pending.RoomId != m.RoomId)
            {
                await ReplyAsync(rt, m, RemoteChannelTexts.PromptGone).ConfigureAwait(false);
                return;
            }
            if (index < 0 || index >= pending.Answers.Count) return;
            await AnswerPromptAsync(rt, pending, pending.Answers[index], m).ConfigureAwait(false);
        }

        private async Task AnswerPromptAsync(Runtime rt, PendingPrompt pending, PromptAnswer answer, ChannelInbound m)
        {
            bool resolved;
            lock (pending) resolved = pending.Resolved;
            if (resolved)
            {
                await ReplyAsync(rt, m, RemoteChannelTexts.PromptGone).ConfigureAwait(false);
                return;
            }
            string? result;
            try
            {
                result = _host.AnswerPrompt(pending.DeliveryId, pending.Prompt.Id, answer.Id);
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                _logger.Warn("Remote channels: answer failed (" + ex.GetType().Name + ").");
                await ReplyAsync(rt, m, RemoteChannelTexts.CommandFailed).ConfigureAwait(false);
                return;
            }
            if (result == "stale")
            {
                await ResolveElsewhereAsync(rt, pending).ConfigureAwait(false);
                return;
            }
            if (result != null)
            {
                await ReplyAsync(rt, m, result).ConfigureAwait(false);
                return;
            }
            lock (pending)
            {
                if (pending.Resolved) return;
                pending.Resolved = true;
            }
            _prompts.TryRemove(pending.Token, out _);
            AddActivity(new RemoteActivityEntry
            {
                Connector = rt.Id,
                Kind = RemoteActivityKind.Approval,
                User = Sender(m),
                Room = Place(m),
                Text = RemoteChannelTexts.ActivityAnswer(pending.Prompt.Title, pending.Prompt.Kind == RemotePromptKind.Input ? RemoteChannelTexts.ActivityTextAnswer : answer.Label),
            });
            await ClosePromptAsync(rt, pending, RemoteChannelTexts.Answered(answer.Label, Sender(m))).ConfigureAwait(false);
        }

        /// <summary>The prompt was answered in VS or is no longer asked: says so and removes its buttons.</summary>
        private async Task ResolveElsewhereAsync(Runtime rt, PendingPrompt pending)
        {
            lock (pending)
            {
                if (pending.Resolved) return;
                pending.Resolved = true;
            }
            _prompts.TryRemove(pending.Token, out _);
            await ClosePromptAsync(rt, pending, RemoteChannelTexts.HandledInVs).ConfigureAwait(false);
        }

        private async Task ClosePromptAsync(Runtime rt, PendingPrompt pending, string note)
        {
            var caps = Caps(rt);
            if (caps.Edit && pending.MessageId != null)
            {
                var text = RemoteChannelRenderer.Escape(pending.Header + "\n" + note, caps.Markup);
                await EditAsync(rt, pending.MessageId, pending.RoomId, pending.ThreadId, RemoteChannelRenderer.Fit(text, caps.MaxMessageLength, caps.Markup), null).ConfigureAwait(false);
                return;
            }
            await SendAsync(rt, pending.RoomId, pending.ThreadId, note, pending.MessageId ?? pending.ReplyTo).ConfigureAwait(false);
        }

        // The answer

        private async Task SendAnswerAsync(DeliveryTrack track, RemoteDeliveryUpdate update)
        {
            var rt = track.Runtime;
            var caps = Caps(rt);
            var markup = caps.Markup;
            var max = Math.Max(64, caps.MaxMessageLength);
            var text = string.IsNullOrWhiteSpace(update.Text) ? RemoteChannelTexts.EmptyAnswer : update.Text!;
            var notice = RemoteChannelRenderer.Escape(RemoteChannelTexts.SeeVs, markup);
            foreach (var chunk in AnswerChunks(text, markup, max, update.Truncated, caps.Attachments, notice, out var file))
                await SendAsync(rt, track.RoomId, track.ThreadId, chunk, track.ReplyTo, file: file, rendered: true).ConfigureAwait(false);
        }

        /// <summary>
        /// The rendered messages of an answer: up to 4 chunks; longer → the first chunk with <c>answer.md</c> attached when the adapter
        /// sends files, else 4 chunks and the "see VS" notice (which a truncated answer always gets).
        /// </summary>
        internal static List<string> AnswerChunks(string markdown, string markup, int max, bool truncated, bool attachments, string notice, out ChannelOutboundFile? file)
        {
            file = null;
            var reserve = truncated ? notice.Length + 2 : 0;
            var chunks = RemoteChannelRenderer.Split(markdown, markup, max - reserve, MaxAnswerChunks);
            var needNotice = truncated;
            if (chunks.Count > MaxAnswerChunks)
            {
                if (attachments)
                {
                    file = new ChannelOutboundFile { Name = "answer.md", MediaType = "text/markdown", Content = new UTF8Encoding(false).GetBytes(markdown) };
                    var first = chunks[0];
                    return new List<string> { truncated ? first + "\n\n" + notice : first };
                }
                if (reserve == 0) chunks = RemoteChannelRenderer.Split(markdown, markup, max - notice.Length - 2, MaxAnswerChunks);
                if (chunks.Count > MaxAnswerChunks) chunks.RemoveRange(MaxAnswerChunks, chunks.Count - MaxAnswerChunks);
                needNotice = true;
            }
            if (needNotice) chunks[chunks.Count - 1] += "\n\n" + notice;
            return chunks;
        }

        private void AddTokens(string connectorId, long tokens)
        {
            var now = _clock();
            lock (_usageGate)
            {
                try
                {
                    var usage = RemoteUsage.Load(UsagePath(connectorId), now);
                    usage.Tokens += Math.Max(0, tokens);
                    usage.LastAt = now;
                    usage.Save(UsagePath(connectorId));
                }
                catch (Exception ex) when (LocalStoreJson.IsReadFailure(ex))
                {
                    _logger.Debug("Remote channels: usage not saved (" + ex.GetType().Name + ").");
                }
            }
            SchedulePublish();
        }

        // Sending

        private Task<string?> ReplyAsync(Runtime rt, ChannelInbound m, string text) =>
            SendAsync(rt, m.RoomId, m.ThreadId, text, string.IsNullOrEmpty(m.MessageId) ? null : m.MessageId);

        /// <summary>Sends hub text (escaped here unless <paramref name="rendered"/>) fitted to the adapter; returns the message id or null.</summary>
        private async Task<string?> SendAsync(Runtime rt, string roomId, string? threadId, string text, string? replyTo, IReadOnlyList<ChannelButton>? buttons = null, ChannelOutboundFile? file = null, bool rendered = false)
        {
            IRemoteChannelAdapter? adapter;
            lock (_gate) adapter = rt.Adapter;
            if (adapter == null) return null;
            var caps = Caps(rt);
            var body = rendered ? text : RemoteChannelRenderer.Fit(RemoteChannelRenderer.Escape(text, caps.Markup), caps.MaxMessageLength, caps.Markup);
            var message = new ChannelOutbound
            {
                RoomId = roomId,
                ThreadId = threadId,
                Text = body,
                Markup = caps.Markup,
                Buttons = caps.Buttons && buttons != null ? buttons : Array.Empty<ChannelButton>(),
                ReplyTo = replyTo,
                File = caps.Attachments ? file : null,
            };
            try
            {
                return await adapter.SendAsync(message, _life.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                _logger.Warn("Remote channels: " + rt.Id + " send failed: " + Scrub(ex.Message, rt.Secrets));
                return null;
            }
        }

        private async Task EditAsync(Runtime rt, string messageId, string roomId, string? threadId, string text, IReadOnlyList<ChannelButton>? buttons)
        {
            IRemoteChannelAdapter? adapter;
            lock (_gate) adapter = rt.Adapter;
            var caps = Caps(rt);
            if (adapter == null || !caps.Edit) return;
            try
            {
                await adapter.EditAsync(messageId, new ChannelOutbound
                {
                    RoomId = roomId,
                    ThreadId = threadId,
                    Text = text,
                    Markup = caps.Markup,
                    Buttons = caps.Buttons && buttons != null ? buttons : Array.Empty<ChannelButton>(),
                }, _life.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                _logger.Debug("Remote channels: " + rt.Id + " edit failed: " + Scrub(ex.Message, rt.Secrets));
            }
        }
    }
}
