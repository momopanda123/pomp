using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using Pomp.Internal;
using Pomp.Ui;

namespace Pomp.Hosting
{
    // The composer's command palette lists POMP's own commands and enabled skills under plain names (docs/ui-protocol.md "Slash commands");
    // the engine knows them by their registered names. The text the user typed stays as it is in the conversation; only the prompt that
    // goes to the engine is rewritten, here.
    public sealed partial class PompSession
    {
        /// <summary>
        /// POMP's user-facing commands: the plain name in the palette → the name the POMP extension registers in the engine (the pomp-
        /// prefix keeps them clear of the engine's own commands). Typing the engine name still works; it is just not listed.
        /// </summary>
        internal static readonly IReadOnlyDictionary<string, string> PompCommandNames = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["plan"] = "pomp-plan",
            ["map"] = "pomp-map",
            ["review"] = "pomp-review",
            ["doctor"] = "pomp-doctor",
            ["max"] = "pomp-max",
            ["rules"] = "pomp-rules",
            ["resources"] = "pomp-resources",
            ["guard"] = "pomp-guard",
            ["vs-status"] = "pomp-context",
            ["skill"] = "pomp-skill",
            ["command"] = "pomp-command",
            ["recipe"] = "pomp-recipe",
        };

        /// <summary>POMP's commands that hand their text to the model: the context basket's checked references go with them.</summary>
        private static readonly HashSet<string> ReferenceCommands = new HashSet<string>(StringComparer.Ordinal)
        {
            "pomp-plan", "pomp-map", "pomp-review", "pomp-skill", "pomp-command", "pomp-recipe",
        };

        // Terminal-only spellings in the pinned engine and public actions gated by discovery. A real registered
        // handler or skill still wins. Keep this contract shared with the composer, including before the first catalog.
        private static readonly (HashSet<string> Unavailable, HashSet<string> Workspace) SlashPolicy = ReadSlashPolicy();
        private static (HashSet<string>, HashSet<string>) ReadSlashPolicy()
        {
            using var source = typeof(UiMessage).Assembly.GetManifestResourceStream("Pomp.Ui.RpcSlashFallbacks")!;
            using var reader = new StreamReader(source);
            var policy = JObject.Parse(reader.ReadToEnd());
            HashSet<string> Names(string key) => new HashSet<string>(policy[key]!.Values<string>()!, StringComparer.Ordinal);
            return (Names("unavailable"), Names("workspace"));
        }
        private static readonly Regex NativeSessionDelete = new Regex(@"\A\s*/session[:\s]\s*(?i:delete)(?=\s|\z)", RegexOptions.CultureInvariant);
        private static readonly Regex SlashToken = new Regex(@"\A(\s*)/(skill:\S+|[^\s/:]+:\S*|[^\s/]+)(?=\s|\z)", RegexOptions.CultureInvariant);

        /// <summary>
        /// The engine text for what the user typed. A POMP command name becomes its registered name; a plain skill name becomes
        /// <c>/skill:name</c> when the engine lists that skill and no real command has the plain name (a real command always wins).
        /// RPC reads a leading slash and an ASCII space before arguments. Normalize only recognized commands; leave prose and paths alone.
        /// </summary>
        internal string ResolveSlashCommand(string text) => ResolveSlashCommand(text, null, out _);

        private string? CurrentSlashAction(string text) { ResolveSlashCommand(text, null, out var action); return action; }
        private static InvalidOperationException UnavailableAction(string name) => new InvalidOperationException(PompLanguage.Pick(
            "현재 대화에서 /{0} 명령을 사용할 수 없어요. 명령 목록과 스킬 설정을 확인해 주세요.",
            "/{0} is not available in this conversation. Check the command list and skill settings.",
            name));

        private string ResolveSlashCommand(string text, string? expected, out string? action)
        {
            action = null;
            var match = SlashToken.Match(text);
            if (!match.Success) return expected == null ? text : throw UnavailableAction(expected);
            var name = match.Groups[2].Value;
            if (name is "persistent" or "ultra") throw new InvalidOperationException(PompLanguage.Pick(
                "추론 모드는 채팅 입력창에서 변경하세요.", "Change reasoning modes in the chat composer."));
            if (name == "fresh" || name.StartsWith("fresh:", StringComparison.Ordinal)) throw new InvalidOperationException(PompLanguage.Pick(
                "이 대화에서는 공급자 세션만 초기화할 수 없어요. 새 대화는 /new로 시작하세요.", "Resetting only the provider session is not available here. Use /new to start a new conversation."));
            if (NativeSessionDelete.IsMatch(text)) throw new InvalidOperationException(PompLanguage.Pick(
                "대화를 삭제하려면 /sessions로 대화 목록을 열고 삭제할 대화를 확인하세요.", "To delete a conversation, open /sessions and confirm which one to delete."));
            var explicitSkill = name.StartsWith("skill:", StringComparison.Ordinal);
            var skillId = explicitSkill ? name : "skill:" + name;
            var skillName = explicitSkill ? name.Substring(6) : name;
            PompCommandNames.TryGetValue(name, out var pomp);
            JArray rows;
            bool off;
            lock (_stateLock)
            {
                rows = _availableCommands;
                off = _skillsView.Skills.Any(s => s.Enabled == false && s.Name == skillName);
            }
            var own = false; var builtin = false; var skill = false; var loaded = false; var shadowed = false;
            var colon = name.IndexOf(':');
            var prefix = colon < 0 ? null : name.Substring(0, colon);
            if (SlashPolicy.Workspace.Contains(prefix ?? name)) throw new InvalidOperationException(PompLanguage.Pick(
                "작업 영역은 Visual Studio에서 솔루션이나 폴더를 열어 변경하세요.", "To change the workspace, open the solution or folder in Visual Studio."));
            foreach (var row in rows.OfType<JObject>())
            {
                var known = row.GetString("name");
                var source = row.GetString("source");
                if (known == name && source != "builtin")
                {
                    own = true;
                    if (name == "annotate" && source == "custom") shadowed = true; // opens a native TUI overlay only
                }
                if (IsBuiltinName(row, name)) builtin = true;
                if (prefix != null && IsBuiltinName(row, prefix)) shadowed = true;
                if (known == skillId && (source == null || source == "skill")) skill = true;
                if (pomp != null && known == pomp && (source == null || source == "extension")) loaded = true;
            }
            string? target;
            if (explicitSkill) target = skill && !off ? name : null;
            else if (own) target = !shadowed ? name : null;
            else if (loaded) target = pomp;
            else if (builtin) target = name;
            else if (shadowed && prefix != null) target = PageCommandNames.Contains(prefix) ? null : name;
            else if (skill) target = off ? null : skillId;
            else if (expected == null && pomp == null && !SlashPolicy.Unavailable.Contains(name) && !PompCommandNames.Values.Contains(name, StringComparer.Ordinal) && !off) return text;
            else target = null;
            action = shadowed && !explicitSkill && !own && !builtin ? prefix : target;
            if (target == null || (expected != null && expected != action)) throw UnavailableAction(name);
            var end = match.Length;
            if (name == target && match.Groups[1].Length == 0 && (end == text.Length || text[end] == ' ')) return text;
            if (end == text.Length) return "/" + target;
            if (text[end] == '\r' && end + 1 < text.Length && text[end + 1] == '\n') end++;
            return "/" + target + " " + text.Substring(end + 1);
        }

        /// <summary>
        /// The engine text for a slash command with the context basket's checked references (the page sends them only for such a
        /// command, see slashCommands.ts slashTakesReferences): they follow the command's own text when it hands that text to the model
        /// (<see cref="TakesReferences"/>); any other command goes unchanged. A space always follows the name, which the engine reads up to it.
        /// </summary>
        internal string ComposeSlashCommand(string text, IReadOnlyList<string> attachments, string? expected = null)
        {
            var resolved = ResolveSlashCommand(text, expected, out _);
            if (attachments.Count == 0) return resolved;
            var match = SlashToken.Match(resolved);
            if (!match.Success || !TakesReferences(match.Groups[2].Value)) return resolved;
            var args = resolved.Substring(match.Length).Trim();
            var name = match.Groups[2].Value;
            if (args.Length == 0 && name is "pomp-plan" or "pomp-skill" or "pomp-command" or "pomp-recipe") return resolved;
            return "/" + name + " " + (args.Length > 0 ? args + "\n\n" : "\n") + PromptDisplay.CommandReferencesHeader(CanReadBuffer()) + "\n" + string.Join("\n", attachments.Select(path => "- " + path));
        }

        /// <summary>The engine's model answers this command, or it acts on that model's context or settings: not while Antigravity is selected.</summary>
        private bool NeedsEngineModel(string name)
        {
            if (name is "compact" or "context" || name.Split(':')[0] is "fast" or "ultrafast" || TakesReferences(name)) return true;
            JArray rows;
            lock (_stateLock) rows = _availableCommands;
            return rows.OfType<JObject>().Any(row => row.GetString("name") == name && row.GetString("source") is "custom" or "mcp_prompt");
        }

        /// <summary>One of POMP's task commands, a skill or a prompt file (by engine name): their text goes to the model.</summary>
        private bool TakesReferences(string name)
        {
            if (ReferenceCommands.Contains(name) || name.StartsWith("skill:", StringComparison.Ordinal)) return true;
            JArray rows;
            lock (_stateLock) rows = _availableCommands;
            return rows.OfType<JObject>().Any(row => row.GetString("name") == name && row.GetString("source") == "file");
        }
    }
}
