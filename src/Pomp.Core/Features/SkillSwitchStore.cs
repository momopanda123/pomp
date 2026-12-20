using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Pomp.Hosting;

namespace Pomp.Features
{
    /// <summary>
    /// POMP's per-skill on/off overrides (<c>disabled-skills.json</c> in POMP's data folder, per user
    /// on this machine). Each set holds engine skill names; a name in neither set follows its default
    /// (a catalog skill: its <c>defaultEnabled</c>; anything else: on). The engine overlay's
    /// <c>disabledExtensions</c> is the effective off-set merged with the user's and the workspace's own
    /// <c>disabledExtensions</c> (see <see cref="OmpConfigLayers"/>); the merge keeps applying a user's
    /// hand-written disables that POMP's overlay would otherwise wipe. Names come from the engine
    /// (its command catalog), so anything the engine reports is accepted here, bounded in length (and the file in bytes).
    /// </summary>
    internal sealed class SkillSwitchStore
    {
        /// <summary>The file's size: the switches have no count limit of their own.</summary>
        internal const int MaxBytes = 1024 * 1024;
        internal const int MaxNameLength = 256;
        internal const string FileName = "disabled-skills.json";
        private readonly string file;
        private readonly object? owner;

        /// <summary>
        /// Raised after the switches were stored: the file written and the owner of the store that wrote it. Every conversation's engine
        /// follows the same file, so the other conversations apply the change to their own engine. Raised on the saving thread outside
        /// the file gate; a handler must neither block nor throw.
        /// </summary>
        internal static event Action<string, object?>? Changed;

        internal SkillSwitchStore(string dataDirectory, object? owner = null)
        {
            file = Path.Combine(Path.GetFullPath(dataDirectory), FileName);
            this.owner = owner;
        }

        /// <summary>The file the switches of <paramref name="dataDirectory"/> live in (what <see cref="Changed"/> reports).</summary>
        internal static string FileOf(string dataDirectory) => Path.Combine(Path.GetFullPath(dataDirectory), FileName);

        internal sealed class Overrides
        {
            internal readonly HashSet<string> On = new HashSet<string>(StringComparer.Ordinal);
            internal readonly HashSet<string> Off = new HashSet<string>(StringComparer.Ordinal);
        }

        internal Overrides Load() => Load(forWrite: false, out _);

        private Overrides Load(bool forWrite, out string? hash)
        {
            try
            {
                var root = LocalStoreJson.Read(file, MaxBytes, forWrite, out hash);
                return root == null ? new Overrides() : ValidateCurrent(root, allowVersionStamp: !forWrite);
            }
            catch (Exception ex) when (LocalStoreJson.IsReadFailure(ex))
            {
                if (forWrite) throw new InvalidOperationException(PompLanguage.Pick("스킬 설정 파일을 읽을 수 없어 바꾸지 않았어요.", "The skill switch file could not be read and was not changed."));
                hash = null;
                return new Overrides();
            }
        }

        internal static Overrides ValidateCurrent(JObject root, bool allowVersionStamp = false)
        {
            var extra = allowVersionStamp && root["version"] != null && root["version"] is not JContainer ? 1 : 0;
            if (root.Count != 2 + extra || root["on"] is not JArray on || root["off"] is not JArray off)
                throw new InvalidDataException("Invalid skill switches.");
            var result = new Overrides();
            ReadNames(on, result.On);
            ReadNames(off, result.Off);
            // A name in both sets (hand-edited) reads as off: the safer direction.
            result.On.ExceptWith(result.Off);
            return result;
        }

        private static void ReadNames(JArray list, HashSet<string> names)
        {
            foreach (var item in list)
            {
                if (item.Type != JTokenType.String) throw new InvalidDataException("Invalid skill name.");
                var name = (string)item!;
                ValidateName(name);
                names.Add(name);
            }
        }

        internal static void ValidateName(string name)
        {
            // Engine-reported names: anything printable without whitespace or control characters (a namespaced "ns/dup" or a colon form included).
            if (string.IsNullOrEmpty(name) || name.Length > MaxNameLength || name.Any(c => char.IsWhiteSpace(c) || char.IsControl(c))) throw new ArgumentException(PompLanguage.Pick("스킬 이름이 올바르지 않아요.", "The skill name is invalid."));
        }

        /// <summary>Switches <paramref name="name"/> explicitly on or off; true when the stored sets changed.</summary>
        internal bool Set(string name, bool enabled)
        {
            return SetMany(new[] { name }, enabled);
        }

        /// <summary>Switches every name in <paramref name="names"/> explicitly on or off; true when the stored sets changed.</summary>
        internal bool SetMany(IEnumerable<string> names, bool enabled)
        {
            var wanted = new HashSet<string>(names, StringComparer.Ordinal);
            foreach (var name in wanted) ValidateName(name);
            lock (ToolResourceFiles.Gate)
            {
                var current = Load(forWrite: true, out var hash);
                var changed = false;
                foreach (var name in wanted)
                {
                    if (enabled) { changed |= current.Off.Remove(name); changed |= current.On.Add(name); }
                    else { changed |= current.On.Remove(name); changed |= current.Off.Add(name); }
                }

                if (!changed) return false;
                Save(current, hash);
            }

            Changed?.Invoke(file, owner);
            return true;
        }

        /// <summary>Clears both overrides of <paramref name="name"/> (back to its default); true when the stored sets changed.</summary>
        internal bool Reset(string name)
        {
            ValidateName(name);
            lock (ToolResourceFiles.Gate)
            {
                var current = Load(forWrite: true, out var hash);
                if (!current.On.Remove(name) && !current.Off.Remove(name)) return false;
                Save(current, hash);
            }

            Changed?.Invoke(file, owner);
            return true;
        }

        internal static void NotifyUpdated(string file) => Changed?.Invoke(file, null);

        private void Save(Overrides overrides, string? hash)
        {
            var text = new JObject {
                ["on"] = new JArray(overrides.On.OrderBy(n => n, StringComparer.Ordinal)),
                ["off"] = new JArray(overrides.Off.OrderBy(n => n, StringComparer.Ordinal)) }.ToString(Formatting.None);
            try { LocalStoreJson.Write(file, text, MaxBytes, hash); }
            catch (InvalidDataException) { throw new InvalidOperationException(PompLanguage.Pick("스킬 켜기·끄기 파일이 너무 커요.", "The skill switch file is too large.")); }
        }
    }
}
