using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using Pomp.Permissions;
using Pomp.Protocol;

namespace Pomp.Hosting
{
    /// <summary>
    /// Maps omp's tool-approval select onto a <see cref="PermissionRequest"/>. The host only answers
    /// the call-once option ("Approve" or "Approve Once") or "Deny", never an engine session/target/directory
    /// grant that would bypass the host gate on subsequent calls.
    /// </summary>
    internal static class OmpApprovalMapper
    {
        private static readonly HashSet<string> ProcessTools = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "bash", "eval", "python", "shell", "sh", "zsh", "cmd", "powershell", "pwsh", "exec", "run", "terminal",
        };

        // Only actual built-ins from the pinned engine. A plugin named "delete" or "notebook" has no
        // declared file-write semantics. Even the native editing tools can dispatch non-file actions.
        private static readonly HashSet<string> FileWriteTools = new HashSet<string>(StringComparer.Ordinal)
        {
            "edit", "write", "ast_edit", "context_notes", "new_context",
        };

        private static readonly Regex DiskWriteHeader = new Regex(
            @"\AAllow tool: write\r?\nPath: ([^\r\n]+)\r?\nContent:\r?\n", RegexOptions.CultureInvariant);
        private static readonly Regex DiskEditDetails = new Regex(
            @"\AAllow tool: edit(?:\r?\nFile: (?<path>[^\r\n]+))+(?:\r?\nMove: (?<path>[^\r\n]+?) → (?<path>[^\r\n]+))*\z", RegexOptions.CultureInvariant);
        private static readonly Regex AmbiguousDiskTarget = new Regex(
            @"[a-zA-Z][a-zA-Z0-9+.\-]+:|[/\\]\.[/\\]|(?:^|[/\\\s])\.\.(?:[/\\\s]|$)", RegexOptions.CultureInvariant);
        private static readonly char[] AstScopeCharacters = { '\r', '\n', '*', '?', '[', '{' };

        /// <summary>True when the request has omp's approval title and its known call-once/grant option ordering.</summary>
        public static bool IsApprovalPrompt(ExtensionUiRequestFrame request)
        {
            var options = request.Options;
            if (request.Method != OmpUiMethods.Select || request.Title == null
                || !request.Title.StartsWith(OmpApprovalPrompt.TitlePrefix, StringComparison.Ordinal)
                || options == null || options.Count < 2 || options.Count > 7
                || options[options.Count - 1] != OmpApprovalPrompt.Deny) return false;
            var onceIndex = options.IndexOf(OmpApprovalPrompt.ApproveOnce);
            if (onceIndex < 0)
                return (options.Count == 2 || (options.Count == 3 && IsSessionOption(options[1])))
                    && options[0] == OmpApprovalPrompt.Approve;
            var sessionCount = options.Count - onceIndex - 2;
            if (sessionCount < 0 || sessionCount > 1 || (sessionCount == 1 && !IsSessionOption(options[onceIndex + 1])))
                return false;
            if (onceIndex != 2 && onceIndex != 4) return false;
            var grants = onceIndex / 2;
            for (var i = 0; i < grants; i++)
            {
                var label = options[i];
                if (label != OmpApprovalPrompt.Approve && label != "Approve File"
                    && (label == null || !label.StartsWith("Approve Directory: ", StringComparison.Ordinal)
                        || label.Length <= "Approve Directory: ".Length)) return false;
                if (options[i + grants] != "Always " + label) return false;
            }
            return grants != 2 || options[0]!.StartsWith("Approve Directory: ", StringComparison.Ordinal)
                && (options[1] == OmpApprovalPrompt.Approve || options[1] == "Approve File");
        }

        /// <summary>The only approval answer that does not install an engine-side remembered grant.</summary>
        public static string ApproveThisCall(ExtensionUiRequestFrame request) =>
            request.Options?.Contains(OmpApprovalPrompt.ApproveOnce) == true ? OmpApprovalPrompt.ApproveOnce : OmpApprovalPrompt.Approve;

        private static bool IsSessionOption(string? option) =>
            option != null
            && option.Length > OmpApprovalPrompt.SessionOptionPrefix.Length + OmpApprovalPrompt.SessionOptionSuffix.Length
            && option.StartsWith(OmpApprovalPrompt.SessionOptionPrefix, StringComparison.Ordinal)
            && option.EndsWith(OmpApprovalPrompt.SessionOptionSuffix, StringComparison.Ordinal);

        /// <summary>Maps an approval prompt; null when <paramref name="request"/> is not one.</summary>
        public static PermissionRequest? TryMap(ExtensionUiRequestFrame request)
        {
            if (!IsApprovalPrompt(request))
            {
                return null;
            }

            var title = request.Title!;
            var firstLineEnd = title.IndexOfAny(new[] { '\r', '\n' });
            var firstLine = firstLineEnd < 0 ? title : title.Substring(0, firstLineEnd);
            var toolName = firstLine.Substring(OmpApprovalPrompt.TitlePrefix.Length).Trim();
            var kind = MapKind(toolName);
            string? target = null;
            var options = request.Options!;
            // Only mode-sourced prompts offer a scoped/session grant. A two-choice prompt can be an
            // explicit tools.approval.<tool>: prompt, even when there is no Reason line.
            var modePrompt = options.Count > 2;
            var forced = IsForcedPrompt(title);
            var requiresPerson = !modePrompt;
            // The one tool override omp itself skips in yolo: the built-in critical-command heuristic,
            // not a configured bash pattern, provider check, or restricted folder.
            if (toolName == "bash" && title.StartsWith("Allow tool: bash\nReason: Critical pattern detected\n", StringComparison.Ordinal)
                && !title.Contains(OmpApprovalPrompt.ProviderSafetyChecksPrefix)) requiresPerson = false;

            // Eval preludes use two choices even for mode-sourced prompts. Only the native resolver can
            // distinguish those from explicit tools.approval.computer: prompt. Unknown engines stay manual.
            if (toolName == "computer")
                requiresPerson = forced || (!modePrompt && request.PompComputerApproval != "action");
            if (toolName == "write")
            {
                var path = DiskWriteHeader.Match(title);
                if (path.Success && IsDiskDetail(path.Groups[1].Value))
                {
                    target = path.Groups[1].Value;
                    if (modePrompt) forced = false; // "Reason:" in the new file content isn't an engine header.
                }
                else
                {
                    // Not one plain workspace file (an internal URL such as agent:// or local://, an ambiguous or
                    // elided path): never apply omp:write or a remembered grant, and leave the decision to a person.
                    kind = PermissionKind.Other;
                    forced = true;
                    requiresPerson = true;
                }
            }
            else if (toolName == "ast_edit")
            {
                // In the pinned formatter the final row names ALL paths. Pattern and Replacement are
                // arbitrary multiline source text. Never use those as targets, or trust a duplicate
                // Paths row which could conceal the real one in an injected newline.
                const string marker = "\nPaths: ";
                var start = title.IndexOf(marker, StringComparison.Ordinal);
                if (start >= 0 && start == title.LastIndexOf(marker, StringComparison.Ordinal))
                {
                    var paths = title.Substring(start + marker.Length);
                    if (paths.IndexOfAny(AstScopeCharacters) < 0 && IsDiskDetail(paths))
                    {
                        target = paths;
                        if (modePrompt && title.StartsWith("Allow tool: ast_edit\nPattern: ", StringComparison.Ordinal)) forced = false;
                    }
                }
                if (target == null)
                {
                    kind = PermissionKind.Other;
                    forced = true;
                }
            }
            else if (toolName == "edit")
            {
                // The pinned edit formatter emits only File and Move targets, never the patch body.
                var files = DiskEditDetails.Match(title);
                var complete = files.Success;
                if (complete)
                    foreach (Capture file in files.Groups["path"].Captures)
                        if (!IsDiskDetail(file.Value)) { complete = false; break; }
                if (!complete)
                {
                    kind = PermissionKind.Other;
                    forced = true;
                }
            }

            return new PermissionRequest
            {
                RequestId = request.Id,
                Source = PermissionSource.OmpApproval,
                Kind = kind,
                ToolName = toolName,
                Title = firstLine.Trim(),
                Message = title,
                Target = target,
                Timeout = request.Timeout is int ms && ms > 0 ? TimeSpan.FromMilliseconds(ms) : (TimeSpan?)null,
                CanRemember = !forced && !requiresPerson,
                RequiresUserDecision = requiresPerson,
            };
        }

        /// <summary>Disk endpoints only, including targets too ambiguous for a remembered grant.
        /// Never search a write preview, an AST replacement, a diff or a command for paths.</summary>
        internal static IEnumerable<string> DiskTargets(PermissionRequest request)
        {
            if (request.Target is string target)
            {
                yield return target;
                if (request.ToolName is "ast_edit" or "edit_buffer_hashline" && target.IndexOf(',') >= 0)
                    foreach (var file in target.Split(',')) yield return file.Trim();
            }
            if (request.Source != PermissionSource.OmpApproval || request.Message is not string title) yield break;
            if (request.ToolName == "write" && request.Target != null) yield break;
            if (request.ToolName is not ("write" or "edit" or "ast_edit")) yield break;

            // A forced prompt can have a reason between the title and the native details.
            var header = Regex.Match(title, @"\AAllow tool: (?:write|edit|ast_edit)(?<reason>\r?\nReason: [^\r\n]*)");
            if (header.Success) title = title.Remove(header.Groups["reason"].Index, header.Groups["reason"].Length);
            if (request.ToolName == "write")
            {
                var path = DiskWriteHeader.Match(title);
                if (path.Success) yield return path.Groups[1].Value;
            }
            else if (request.ToolName == "edit")
            {
                var files = DiskEditDetails.Match(title);
                foreach (Capture row in files.Groups["path"].Captures) yield return row.Value;
            }
            else if (request.Target == null)
            {
                const string marker = "\nPaths: ";
                var index = title.LastIndexOf(marker, StringComparison.Ordinal);
                if (index >= 0)
                    foreach (var file in title.Substring(index + marker.Length).Split(',')) yield return file.Trim();
            }
        }

        private static bool IsDiskDetail(string text) =>
            text.Length > 0 && !text.Contains("://") && !text.Contains(@"\\") && !text.Contains("//")
            && !AmbiguousDiskTarget.IsMatch(text) && !text.Contains("[…") && !text.Contains("(unknown)") && !text.Contains("(missing)");

        /// <summary>
        /// A prompt omp forces despite its ordinary approval tier: a <c>Reason:</c> line (the tool's own
        /// policy, e.g. a dangerous command) or <c>Provider safety checks:</c> (computer use). The
        /// request cannot create a remembered grant. Computer provider safety checks always require a person.
        /// </summary>
        public static bool IsForcedPrompt(string title)
        {
            foreach (var line in title.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var trimmed = line.TrimStart();
                if (trimmed.StartsWith(OmpApprovalPrompt.ReasonPrefix, StringComparison.Ordinal)
                    || trimmed.StartsWith(OmpApprovalPrompt.ProviderSafetyChecksPrefix, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>Display kind of a native tool; TryMap also checks the action and its approval provenance.</summary>
        public static PermissionKind MapKind(string toolName)
        {
            if (string.IsNullOrEmpty(toolName))
            {
                return PermissionKind.Other;
            }

            if (ProcessTools.Contains(toolName)
                || toolName.IndexOf("bash", StringComparison.OrdinalIgnoreCase) >= 0
                || toolName.IndexOf("shell", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return PermissionKind.ProcessExec;
            }

            return FileWriteTools.Contains(toolName) ? PermissionKind.FileWrite : PermissionKind.Other;
        }
    }
}
