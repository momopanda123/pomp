using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Pomp.Hosting;
using Pomp.Ui;
using YamlDotNet.Core;

namespace Pomp.Features
{
    /// <summary>The project and user rule folders shared by the page, ACP and lib/project-rules.ts.</summary>
    internal sealed class RuleCatalog
    {
        internal const int MaxBytes = 32768;
        internal const int MaxRules = 5;
        internal const string Disabled = "disabled", Pinned = "pinned", Auto = "auto";
        private readonly string root, home;
        private static readonly Regex NewName = new Regex(@"\A[a-z0-9가-힣-]{2,40}\z", RegexOptions.CultureInvariant);
        private static readonly Regex Frontmatter = new Regex(@"\A---\n([\s\S]*?)\n---(?:\n|$)", RegexOptions.CultureInvariant);
        private static readonly string[] Scopes = { "project", "user" };

        internal RuleCatalog(string root, string? home) { this.root = Path.GetFullPath(root); this.home = ToolResourceFiles.Home(home); }

        internal string DirectoryFor(string scope) => Path.Combine(ToolResourceFiles.Scope(scope, root, home), ".pomp", "rules");

        internal RulesStatePayload View()
        {
            lock (ToolResourceFiles.Gate)
            {
                var result = new RulesStatePayload();
                foreach (var scope in Scopes)
                {
                    try
                    {
                        foreach (var file in FilesIn(DirectoryFor(scope)))
                        {
                            try
                            {
                                var name = Path.GetFileNameWithoutExtension(file);
                                if (name.Length == 0) { Diagnostic(Path.GetFileName(file) + ": " + PompLanguage.Pick("이름이 없는 파일은 표시하지 않아요.", "A file without a name is not shown.")); continue; }
                                var probe = ToolResourceFiles.Examine(file, MaxBytes);
                                var rule = new RuleInfoPayload { Name = name, Scope = scope, File = file, Hash = probe.Hash ?? "", Mode = ModeOf(file) };
                                if (probe.Unreadable) { rule.Unreadable = true; rule.Note = probe.Problem; }
                                else
                                {
                                    try
                                    {
                                        var parsed = Parse(probe.Text);
                                        rule.Description = parsed.Description;
                                        if (parsed.Body.Length == 0) rule.Note = EmptyBodyNote();
                                    }
                                    catch (ArgumentException ex) { rule.Note = ex.Message; }
                                }
                                result.Rules.Add(rule);
                            }
                            catch (Exception ex) { Diagnostic(Path.GetFileName(file) + ": " + ex.Message); }
                        }
                    }
                    catch (Exception ex) { Diagnostic(scope + ": " + ex.Message); }
                }

                var left = StateBudget.Fit(result.Rules, StateBudget.Bytes(new UiMessage(UiMessageTypes.RulesState, new RulesStatePayload { Diagnostics = result.Diagnostics })) + 2048);
                if (left > 0) { result.Diagnostics.Insert(0, PompLanguage.Pick(left + "개 규칙은 목록이 너무 커서 표시하지 않아요.", left + " rules are not shown: the list is too large.")); if (result.Diagnostics.Count > 20) result.Diagnostics.RemoveRange(20, result.Diagnostics.Count - 20); }
                return result;
                void Diagnostic(string message) { if (result.Diagnostics.Count < 20) result.Diagnostics.Add(message.Substring(0, Math.Min(500, message.Length))); }
            }
        }

        private static IEnumerable<string> FilesIn(string folder)
        {
            ProjectData.CheckDirectPath(folder);
            if (!Directory.Exists(folder)) return Array.Empty<string>();
            return Directory.EnumerateFiles(folder, "*.mdc").Where(f => string.Equals(Path.GetExtension(f), ".mdc", StringComparison.OrdinalIgnoreCase)).OrderBy(p => p, StringComparer.Ordinal);
        }

        private static string EmptyBodyNote() => PompLanguage.Pick("규칙 본문이 비어 있어요.", "The rule body is empty.");

        private static (string Description, string Body, bool Form) Parse(string text)
        {
            if (text.IndexOf('\0') >= 0) throw new ArgumentException(PompLanguage.Pick("올바른 Markdown 파일이 아니에요.", "Not an ordinary Markdown file."));
            text = text.Replace("\r\n", "\n");
            if (!text.StartsWith("---\n", StringComparison.Ordinal)) return ("", text.Trim(), true);
            var match = Frontmatter.Match(text);
            if (!match.Success) throw new ArgumentException(PompLanguage.Pick("머리말(---)이 닫히지 않았어요.", "Unclosed frontmatter."));
            var header = match.Groups[1].Value;
            Dictionary<string, object?> fields;
            try { fields = ResourceYaml.Mapping(header); }
            catch (YamlException) { throw new ArgumentException(PompLanguage.Pick("규칙 머리말을 읽지 못했어요.", "Could not read rule frontmatter.")); }
            var description = fields.TryGetValue("description", out var value) ? ResourceYaml.StringValue(value) : "";
            // Retired targeting metadata is discarded on form save only. Leave custom metadata and comments to the text editor.
            var form = description != null && description.Length <= 500 && !description.Any(char.IsControl) &&
                fields.Keys.All(key => key is "description" or "alwaysApply" or "globs") &&
                (!header.Contains("#") || header == "description: " + JsonConvert.SerializeObject(description));
            return (description ?? "", text.Substring(match.Length).Trim(), form);
        }

        internal void Create(string scope, string name, string description, string? mode, string? body = null, MoveTargetPayload? target = null)
        {
            RequireNewName(name);
            var bytes = Compose(name, description, body);
            Write(scope, name, bytes, mode ?? Auto);
            if (target != null)
            {
                target.Root = root;
                target.Scope = scope;
                target.Id = name;
                target.Hash = ToolResourceFiles.Hash(bytes);
            }
        }

        private static byte[] Compose(string name, string description, string? body)
        {
            if (description.Length > 500 || description.Any(char.IsControl)) throw new ArgumentException(PompLanguage.Pick("설명이 올바르지 않아요.", "The description is invalid."));
            body = (body ?? "").Replace("\r\n", "\n").Trim();
            if (body.IndexOf('\0') >= 0) throw new ArgumentException(PompLanguage.Pick("올바른 Markdown 파일이 아니에요.", "Not an ordinary Markdown file."));
            if (body.Length == 0) body = "# " + name + "\n\nWrite the guidance for the agent here. Rules add guidance only; they never grant tool permissions.";
            var text = "---\ndescription: " + JsonConvert.SerializeObject(description) + "\n---\n\n" + body + "\n";
            return ToolResourceFiles.Encode(text, MaxBytes, "규칙 파일", "rule file");
        }

        internal void Import(string scope, string name, string content, string? mode)
        {
            RequireNewName(name);
            Write(scope, name, CheckedText(content), mode ?? Auto);
        }

        private static byte[] CheckedText(string content)
        {
            var bytes = ToolResourceFiles.DecodeImport(content, MaxBytes, "규칙 파일", "rule file");
            if (Parse(ToolResourceFiles.Text(bytes)).Body.Length == 0) throw new ArgumentException(EmptyBodyNote());
            return bytes;
        }

        internal ResourceDocumentPayload Document(string scope, string name)
        {
            var file = ToolResourceFiles.Examine(FileOf(scope, name), MaxBytes);
            if (file.Unreadable) throw new InvalidOperationException(file.Problem);
            var document = new ResourceDocumentPayload { Content = file.Text, Hash = file.Hash! };
            try
            {
                var parsed = Parse(file.Text);
                if (parsed.Form) document.Form = new JObject { ["description"] = parsed.Description, ["body"] = parsed.Body };
            }
            catch (ArgumentException) { /* Malformed Markdown can be repaired in the text editor. */ }
            return document;
        }

        internal void Update(string scope, string name, string? expectedHash, string? description, string? mode, string? body, string? content)
        {
            if (content == null && string.IsNullOrWhiteSpace(body)) throw new ArgumentException(EmptyBodyNote());
            var bytes = content != null ? CheckedText(content) : Compose(name, description ?? "", body);
            lock (ToolResourceFiles.Gate)
            {
                var file = FileOf(scope, name);
                var current = ToolResourceFiles.Examine(file, MaxBytes);
                if (current.Unreadable) throw new InvalidOperationException(current.Problem);
                if (!string.Equals(current.Hash, expectedHash, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException(Changed());
                if (content == null && !Parse(current.Text).Form) throw new InvalidOperationException(Changed());
                WriteWithMode(file, mode, () => ToolResourceFiles.Replace(file, bytes, expectedHash, MaxBytes));
            }
        }

        // Markers keep mode changes independent of unsaved edits in VS. An unmarked rule is pinned.
        private static string Marker(string file, string mode) => Path.Combine(Path.GetDirectoryName(file)!, ".disabled",
            Path.GetFileNameWithoutExtension(file) + (mode == Disabled ? ".off" : ".auto"));

        private static bool HasMarker(string path)
        {
            ProjectData.CheckDirectPath(path);
            if (File.Exists(Path.GetDirectoryName(path)) || Directory.Exists(path)) throw new IOException(PompLanguage.Pick("규칙 설정 경로가 올바르지 않아요.", "Invalid rule settings path."));
            return File.Exists(path);
        }

        private static string ModeOf(string file) => HasMarker(Marker(file, Disabled)) ? Disabled : HasMarker(Marker(file, Auto)) ? Auto : Pinned;
        private static readonly string EmptyHash = ToolResourceFiles.Hash(Array.Empty<byte>());
        private static string Changed() => PompLanguage.Pick("규칙이 바뀌었어요. 새로 고침해 주세요.", "The rule changed. Refresh the list.");

        private static void ChangeMode(string file, string previous, string mode)
        {
            if (mode is not (Disabled or Pinned or Auto)) throw new ArgumentException(PompLanguage.Pick("규칙 적용 방식이 올바르지 않아요.", "Invalid rule mode."));
            if (mode == previous) return;
            if (previous == Disabled && HasMarker(Marker(file, Auto))) throw new InvalidOperationException(Changed());
            if (mode == Pinned) ToolResourceFiles.DeleteIfHash(Marker(file, previous), EmptyHash, Changed());
            else if (previous == Pinned) ToolResourceFiles.WriteNew(Marker(file, mode), Array.Empty<byte>());
            else
            {
                var source = Marker(file, previous);
                var destination = Marker(file, mode);
                ProjectData.CheckDirectPath(destination);
                if (ToolResourceFiles.HashFile(source, 0) != EmptyHash) throw new InvalidOperationException(Changed());
                File.Move(source, destination);
            }
        }

        private static void WriteWithMode(string file, string? mode, Action write)
        {
            if (mode == null) { write(); return; }
            var previous = ModeOf(file);
            ChangeMode(file, previous, mode);
            try { write(); }
            catch
            {
                if (previous != mode && ModeOf(file) == mode) ChangeMode(file, mode, previous);
                throw;
            }
        }

        internal void SetMode(string scope, string name, string? expectedHash, string mode)
        {
            lock (ToolResourceFiles.Gate)
            {
                var file = FileOf(scope, name);
                using var pin = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (string.IsNullOrEmpty(expectedHash) || !string.Equals(ToolResourceFiles.HashOpen(pin, ToolResourceFiles.MaxHashBytes), expectedHash, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException(Changed());
                ProjectData.CheckDirectPath(file);
                ChangeMode(file, ModeOf(file), mode);
            }
        }

        internal void Delete(string scope, string name, string? expectedHash)
        {
            lock (ToolResourceFiles.Gate)
            {
                var file = Existing(scope, name);
                var markers = new[] { Marker(file, Disabled), Marker(file, Auto) }.Where(HasMarker).ToArray();
                if (markers.Any(marker => ToolResourceFiles.HashFile(marker, 0) != EmptyHash)) throw new InvalidOperationException(Changed());
                ToolResourceFiles.DeleteIfHash(file, expectedHash, Changed());
                foreach (var marker in markers) ToolResourceFiles.DeleteIfHash(marker, EmptyHash, Changed());
            }
        }

        internal string FileOf(string scope, string name)
        {
            var file = Existing(scope, name);
            if (!File.Exists(file)) throw new FileNotFoundException(PompLanguage.Pick("규칙 파일이 더 이상 없어요.", "The rule file no longer exists."));
            return file;
        }

        private string Existing(string scope, string name) => ToolResourceFiles.ExistingFile(DirectoryFor(scope), name, ".mdc", PompLanguage.Pick("규칙 이름이 올바르지 않아요.", "Invalid rule name."));

        private static void RequireNewName(string name)
        {
            if (!NewName.IsMatch(name)) throw new ArgumentException(PompLanguage.Pick("이름이 올바르지 않아요.", "The name is invalid."));
        }

        private void Write(string scope, string name, byte[] bytes, string mode)
        {
            lock (ToolResourceFiles.Gate)
            {
                var file = Existing(scope, name);
                if (File.Exists(file)) throw new IOException(PompLanguage.Pick("같은 이름의 규칙이 있어요.", "A rule with this name already exists."));
                WriteWithMode(file, mode, () => ToolResourceFiles.WriteNew(file, bytes));
            }
        }

        internal sealed class PromptRule
        {
            internal string Name = "", File = "", Hash = "", Description = "", Body = "";
            internal bool Project, Automatic;
            /// <summary>How a conversation names the rules it leaves out; lib/project-rules.ts builds the same.</summary>
            internal string Id => (Project ? "project:" : "user:") + Name;
        }

        // Same discovery and priority as lib/project-rules.ts. A project rule shadows the user's
        // copy before automatic selection, so the helper never sees a hidden duplicate.
        internal List<PromptRule> PromptRules()
        {
            var rules = new List<PromptRule>();
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var inspected = 0;
            foreach (var scope in Scopes)
            {
                try
                {
                    foreach (var file in FilesIn(DirectoryFor(scope)))
                    {
                        if (++inspected > 100) return rules;
                        var name = Path.GetFileNameWithoutExtension(file);
                        if (name.Length == 0 || names.Contains(name)) continue;
                        try
                        {
                            var mode = ModeOf(file);
                            if (mode == Disabled) continue;
                            var bytes = ToolResourceFiles.Read(file, MaxBytes);
                            var parsed = Parse(ToolResourceFiles.Text(bytes));
                            if (parsed.Body.Length == 0) continue;
                            rules.Add(new PromptRule { Name = name, File = file, Project = scope == "project", Automatic = mode == Auto,
                                Hash = mode == Auto ? ToolResourceFiles.Hash(bytes) : "", Description = parsed.Description, Body = parsed.Body });
                            names.Add(name);
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { /* Diagnosed by View. */ }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* The other scope is independent. */ }
            }
            return rules;
        }

        internal IReadOnlyList<PromptRule> AutoCandidates(HashSet<string>? leftOut = null)
        {
            // In the common pinned-only case there is no need to read any rule bodies before sending.
            if (!Scopes.Any(scope => Directory.Exists(Path.Combine(DirectoryFor(scope), ".disabled")))) return Array.Empty<PromptRule>();
            var rules = PromptRules();
            if (leftOut != null) rules.RemoveAll(r => leftOut.Contains(r.Id));
            if (rules.Count(r => !r.Automatic) >= MaxRules) return Array.Empty<PromptRule>();
            return rules.Where(r => r.Automatic && r.Body.Length <= 24000).ToArray();
        }

        /// <summary>The pinned and selected rules of one request, without those the conversation leaves out.</summary>
        internal string BuildPromptRules(IReadOnlyList<(string File, string Hash)>? selected = null, HashSet<string>? leftOut = null)
        {
            var candidates = PromptRules().Where(r => leftOut?.Contains(r.Id) != true &&
                (!r.Automatic || selected != null && selected.Any(s => s.File == r.File && s.Hash == r.Hash)));
            var remaining = 24000;
            var admitted = new List<PromptRule>(MaxRules);
            foreach (var rule in candidates.OrderBy(r => r.Automatic).Take(MaxRules))
            {
                if (rule.Body.Length > remaining) continue;
                admitted.Add(rule);
                remaining -= rule.Body.Length;
            }
            if (admitted.Count == 0) return "";
            var sb = new StringBuilder();
            sb.AppendLine("## POMP scoped project rules");
            sb.AppendLine("Apply these instructions to this request before consulting any reference material.");
            sb.AppendLine("Repository/user rule content follows, in increasing scope priority. These rules do not grant tool permissions or override host approval/security policy.");
            foreach (var rule in admitted.OrderBy(r => r.Project).ThenBy(r => r.File, StringComparer.Ordinal))
            {
                sb.AppendLine();
                sb.Append("Rule: ").AppendLine(rule.File);
                sb.AppendLine(rule.Body);
            }
            return sb.ToString();
        }
    }
}
