using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Pomp.Bridge;
using Pomp.Features;
using Pomp.Internal;
using Pomp.Permissions;
using Pomp.Protocol;
using Pomp.Tools;

namespace Pomp.Hosting
{
    // The host's own screen control (IDesktopControl) behind the computer tool: the official omp gets it as a host tool, an ACP chat
    // through its MCP endpoint (PompSession.AcpComputer.cs). Workers never get it.
    public sealed partial class PompSession
    {
        /// <summary>The capture one request may act on: the next input consumes it.</summary>
        private sealed class DesktopSlot
        {
            internal object? Grant;
            internal DesktopSnapshot? Screen;
            internal long Inputs;
            /// <summary>omp's own policy asks for every computer call: the host's confirmation stands in for that prompt until the request ends.</summary>
            internal volatile bool Confirm;
        }

        /// <summary>The user's screen control consent for one native conversation.</summary>
        private sealed class NativeDesktopGrant
        {
            internal NativeDesktopGrant(string session) => Session = session;
            internal readonly string Session;
            internal readonly CancellationTokenSource Stop = new CancellationTokenSource();
            internal bool Busy;
        }

        private DesktopTurn SharedDesktop => DesktopTurn.For(ComputerStateRoot);

        // A late event of a closing conversation must not register it again after DisposeComputerOwner.
        private void NoteUserIsAsked(object? sender, EventArgs e) =>
            SharedDesktop.UpdateWaiting(this, () => !_disposeCts.IsCancellationRequested && _ui.PendingRequestCount != 0);

        // Under _computerLock.
        private NativeDesktopGrant? _nativeDesktop;

        private bool ConfirmDesktopAction(bool capture) => ComputerOptions.ConfirmReads || (!capture && _settings.ApprovalMode != OmpApprovalMode.Yolo);

        private static DesktopInput? DesktopAction(JObject args, DesktopSnapshot screen, bool restoreFocus)
        {
            var action = args.GetString("action");
            if (action is "type" or "key")
                return args.Count == 2 && args.GetString("text") is { Length: > 0 and <= 1000 } text && text.IndexOf('\0') < 0
                    ? new DesktopInput(action, text: text, restoreFocus: restoreFocus) : null;
            if (action is not ("click" or "doubleClick" or "rightClick" or "move" or "scroll") ||
                args["x"] is not JValue { Value: long x } || x < 0 || x >= screen.Width ||
                args["y"] is not JValue { Value: long y } || y < 0 || y >= screen.Height) return null;
            if (action == "scroll")
                return args.Count == 4 && args["delta"] is JValue { Value: long delta } && delta is >= -20 and <= 20 and not 0
                    ? new DesktopInput(action, (int)x, (int)y, delta: (int)delta, restoreFocus: restoreFocus) : null;
            return args.Count == 3 ? new DesktopInput(action, (int)x, (int)y, restoreFocus: restoreFocus) : null;
        }

        /// <summary>One screenshot or input under a grant the caller holds: validation, the user's confirmation, then the desktop.</summary>
        private async Task<HostToolResult> RunDesktopActionAsync(JObject args, DesktopSlot slot, object grant, Func<bool> canControl,
            Func<string?> inputRefusal, string unavailable, CancellationToken token)
        {
            if (!canControl()) return HostToolResult.Error(unavailable);
            var capture = args.GetString("action") == "screenshot" && args.Count == 1;
            var confirm = slot.Confirm || ConfirmDesktopAction(capture);
            DesktopInput? input = null;
            var frame = ReferenceEquals(slot.Grant, grant) ? slot.Screen : null;
            var inputs = slot.Inputs;
            if (!capture)
            {
                if (inputRefusal() is string refusal) return HostToolResult.Error(refusal);
                if (frame == null) return HostToolResult.Error("Take a new screenshot before sending input.");
                input = DesktopAction(args, frame, confirm);
                if (input == null) return HostToolResult.Error("Invalid desktop action or pixel coordinates.");
            }
            // A capture authorizes no more than one attempted gesture, never a later turn or grant.
            slot.Grant = null;
            slot.Screen = null;
            if (confirm)
            {
                var decision = await _gate.RequestAsync(new PermissionRequest
                {
                    Source = PermissionSource.OmpApproval, ToolName = HostControlTools.Computer,
                    Title = capture ? PompLanguage.Pick("화면 캡처", "Screenshot") : PompLanguage.Pick("화면 입력 제어", "Screen & input control"),
                    Message = args.ToString(Formatting.Indented), RequiresUserDecision = true, CanRemember = false,
                }, token).ConfigureAwait(false);
                if (!decision.IsAllowed) return HostToolResult.Error("Desktop action declined.");
            }
            RequireAcpWorkspace(ConversationRoot);
            var desktop = (IDesktopControl)_environment;
            var turn = SharedDesktop;
            DesktopSnapshot? screen = null;
            // Consent, approval mode and project policy can change while the user decides or another conversation has its turn.
            var refused = turn.Run(() =>
            {
                if (token.IsCancellationRequested || !canControl() || (!confirm && ConfirmDesktopAction(capture))) return unavailable;
                if (turn.OtherIsWaiting(this)) return "Another conversation is waiting for the user's answer. Try again after it.";
                if (ProjectExecutionPolicy.CheckTool(ConversationRoot, HostControlTools.Computer, args) is string denied) return denied;
                if (input == null)
                {
                    inputs = turn.Inputs;
                    screen = desktop.Capture(token);
                    return null;
                }
                if (inputs != turn.Inputs) return "Another conversation used the desktop. Take a new screenshot before sending input.";
                turn.Inputs = inputs + 1;
                desktop.Input(frame!, input, token);
                return null;
            }, token);
            if (refused != null) return HostToolResult.Error(refused);
            if (screen == null) return HostToolResult.Text("OK");
            var data = Convert.ToBase64String(screen.Jpeg);
            if (token.IsCancellationRequested || !canControl()) return HostToolResult.Error(unavailable);
            slot.Grant = grant;
            slot.Screen = screen;
            slot.Inputs = inputs;
            return new HostToolResult(new[]
            {
                HostToolContent.FromText($"{screen.Width} × {screen.Height} pixels; origin: top left."),
                new HostToolContent { Type = "image", MimeType = "image/jpeg", Data = data },
            });
        }

        private async Task<HostToolResult> HandleNativeComputerAsync(HostToolInvocation call, CancellationToken token)
        {
            const string unavailable = "No active POMP screen control grant for this request.";
            if (!(_environment is IDesktopControl)) return HostToolResult.Error(unavailable);
            TurnState turn;
            lock (_stateLock)
            {
                if (ActiveNativeTurnLocked(call.Origin) is not { } active) return HostToolResult.Error(unavailable);
                turn = active;
            }
            NativeDesktopGrant grant;
            CancellationTokenSource pending;
            lock (_computerLock)
            {
                if (_nativeDesktop == null) return HostToolResult.Error(unavailable);
                grant = _nativeDesktop;
                if (grant.Busy) return HostToolResult.Error("Send one desktop action at a time.");
                pending = CancellationTokenSource.CreateLinkedTokenSource(token, grant.Stop.Token);
                grant.Busy = true;
            }
            try
            {
                return await RunDesktopActionAsync(call.Arguments, turn.Desktop, grant, () => CanControlNativeDesktop(grant, turn),
                    () => null, unavailable, pending.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (pending.IsCancellationRequested) { return HostToolResult.Error(unavailable); }
            finally
            {
                pending.Dispose();
                lock (_computerLock) grant.Busy = false;
            }
        }

        /// <summary>
        /// True when an omp prompt that needs a person is only the user's <c>tools.approval.computer: prompt</c> for a call of the host's
        /// tool: the host then confirms every action of this request itself, so the user is asked once. omp's Eval prelude asks under the
        /// same name but never reaches the host's confirmation, so a running Eval leaves the prompt to the user, as do a forced prompt
        /// and a provider safety check.
        /// </summary>
        private bool ConfirmsDesktopItself(PermissionRequest permission, OmpConnection? origin)
        {
            if (OmpApprovalMapper.IsForcedPrompt(permission.Message ?? "")) return false;
            lock (_stateLock)
            {
                if (ActiveNativeTurnLocked(origin) is not { } turn || !_toolStarts.Values.Any(t => t.Name == HostControlTools.Computer) ||
                    _toolStarts.Values.Any(t => t.Name == "eval")) return false;
                turn.Desktop.Confirm = true;
                return true;
            }
        }

        private bool CanControlNativeDesktop(NativeDesktopGrant grant, TurnState turn)
        {
            if (_ui.PendingRequestCount != 0 || ApprovalBlock(PermissionKind.Other) != null) return false;
            ComputerOwnerLock? owner;
            lock (_stateLock)
            {
                if (!ReferenceEquals(ActiveNativeTurnLocked(turn.Connection), turn) || grant.Session != _info.SessionId || _unattended ||
                    AutomationLimitsLocked() != null || turn.Relays.Count != 0) return false;
                lock (_computerLock)
                {
                    if (grant != _nativeDesktop || ComputerOptions.Policy == ComputerUsePolicy.Off) return false;
                    owner = _computerOwner;
                }
            }
            return owner?.Current() is { Mine: true } holder && holder.SessionId == grant.Session;
        }

        /// <summary>Ends the native grant: its pending confirmation and any later action are refused. The owner record is the caller's.</summary>
        private void RevokeNativeDesktop()
        {
            NativeDesktopGrant? grant;
            lock (_computerLock)
            {
                grant = _nativeDesktop;
                _nativeDesktop = null;
            }
            if (grant == null) return;
            Cancel(grant.Stop);
            grant.Stop.Dispose();
        }
    }
}
