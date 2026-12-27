using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Pomp.Hosting;

namespace Pomp.Features
{
    /// <summary>A named tool selection. Any role can use it (<see cref="AgentRole.ToolsPreset"/>).</summary>
    public sealed class ToolPreset
    {
        /// <summary>What a role file links to: another user's preset of the same name is a different one.</summary>
        [JsonIgnore]
        internal string Id { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public List<string> Tools { get; set; } = new List<string>();
        /// <summary>Of the tool list: a save or delete names the list it was shown.</summary>
        public string Hash { get; set; } = string.Empty;
    }

    /// <summary>
    /// The user's presets, one list for every project, in <c>~/.pomp/tool-presets.json</c>:
    /// <c>{ "presets": [ { "id", "name", "tools" } ] }</c>. Names are unique without regard to case. An unreadable file is never overwritten.
    /// </summary>
    internal sealed class ToolPresetStore
    {
        internal const string FileName = "tool-presets.json";
        internal const int MaxNameLength = 40;
        /// <summary>The built-in presets, <see cref="AgentRole.Tools"/> 'all' and 'readOnly', as the page names them in Korean, English and the POMP language.</summary>
        private static readonly (string Korean, string English)[] BuiltinNames = { ("기본", "Default"), ("읽기 도구", "Read tools") };
        private const int MaxBytes = 256 * 1024;
        private readonly string file;

        internal ToolPresetStore(string userHome) => file = Path.Combine(Path.GetFullPath(userHome), ".pomp", FileName);

        internal static bool SameName(string? first, string? second) => string.Equals(first, second, StringComparison.OrdinalIgnoreCase);

        internal static void RefuseBuiltin(string name)
        {
            if (BuiltinNames.Any(builtin => SameName(builtin.Korean, name) || SameName(builtin.English, name) || SameName(PompLanguage.Translate(builtin.English), name)))
                throw new InvalidOperationException(PompLanguage.Pick("기본 제공 프리셋의 이름이에요.", "A built-in preset has this name."));
        }

        internal static string CheckName(string? name)
        {
            var trimmed = name?.Trim() ?? string.Empty;
            if (trimmed.Length is 0 or > MaxNameLength || trimmed.Any(char.IsControl))
                throw new InvalidOperationException(PompLanguage.Pick("프리셋 이름은 1~40자로 입력하세요.", "A preset name must have 1 to 40 characters."));
            return trimmed;
        }

        internal List<ToolPreset> List() => Load(out _);

        internal ToolPreset? Find(string name) => List().FirstOrDefault(preset => SameName(preset.Name, name));

        /// <summary>Adds a preset (<paramref name="expectedHash"/> null) or replaces the one whose tool list still has that hash.</summary>
        internal void Save(string name, IReadOnlyList<string> tools, string? expectedHash)
        {
            var presets = Load(out var stored);
            var index = Expected(presets, name, expectedHash);
            var preset = new ToolPreset { Id = index < 0 ? Guid.NewGuid().ToString("N") : presets[index].Id, Name = name, Tools = tools.ToList() };
            if (index < 0) presets.Add(preset); else presets[index] = preset;
            Write(presets, stored);
        }

        internal void Delete(string name, string? expectedHash)
        {
            var presets = Load(out var stored);
            presets.RemoveAt(Expected(presets, name, expectedHash ?? string.Empty));
            Write(presets, stored);
        }

        /// <summary>The position of the preset the caller was shown (-1: there is none, as the caller expects). Anything else changed meanwhile.</summary>
        internal static int Expected(List<ToolPreset> presets, string name, string? expectedHash)
        {
            var index = presets.FindIndex(preset => SameName(preset.Name, name));
            if (index < 0 && expectedHash == null) return index;
            if (index >= 0 && expectedHash == null)
                throw new InvalidOperationException(PompLanguage.Pick("같은 이름의 프리셋이 이미 있어요.", "A preset with this name already exists."));
            if (index < 0 || presets[index].Hash != expectedHash)
                throw new InvalidOperationException(PompLanguage.Pick("프리셋이 바뀌었어요. 다시 확인하세요.", "The preset changed. Review it again."));
            return index;
        }

        private List<ToolPreset> Load(out string? hash)
        {
            var presets = new List<ToolPreset>();
            var json = LocalStoreJson.Read(file, MaxBytes, forWrite: true, out hash);
            if (json == null) return presets;
            if (json["presets"] is not JArray rows) throw new InvalidDataException("Invalid tool presets.");
            foreach (var row in rows)
            {
                if (row is not JObject || row["id"]?.Type != JTokenType.String || !Guid.TryParseExact((string)row["id"]!, "N", out _)
                    || row["name"]?.Type != JTokenType.String || row["tools"] is not JArray tools || tools.Count == 0
                    || tools.Any(tool => tool.Type != JTokenType.String || !IsToolName((string)tool!)))
                    throw new InvalidDataException("Invalid tool preset.");
                var id = (string)row["id"]!;
                var name = CheckName((string)row["name"]!);
                if (presets.Any(preset => preset.Id == id || SameName(preset.Name, name))) throw new InvalidDataException("Duplicate tool preset.");
                var list = tools.Select(tool => (string)tool!).ToList();
                presets.Add(new ToolPreset { Id = id, Name = name, Tools = list, Hash = ToolResourceFiles.Hash(string.Join("\n", list)) });
            }
            return presets;
        }

        internal static bool IsToolName(string? name) => name != null && name.Trim().Length > 0 && name.Length <= 256 && !name.Any(char.IsControl);

        private void Write(List<ToolPreset> presets, string? stored)
        {
            var json = new JObject
            {
                ["presets"] = new JArray(presets.OrderBy(preset => preset.Name, StringComparer.OrdinalIgnoreCase)
                    .Select(preset => new JObject { ["id"] = preset.Id, ["name"] = preset.Name, ["tools"] = new JArray(preset.Tools) })),
            };
            LocalStoreJson.Write(file, json.ToString(Formatting.Indented) + "\n", MaxBytes, stored);
        }
    }
}
