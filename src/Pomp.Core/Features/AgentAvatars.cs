using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Pomp.Hosting;
using Pomp.Internal;

namespace Pomp.Features
{
    /// <summary>
    /// The pictures of agent roles, by role name: a shape, a color and optionally an image the user chose. A project role's live in
    /// <c>&lt;root&gt;/.pomp/local/avatars.json</c> (deleting <c>.pomp</c> resets them), every other role's (the user's, POMP's own) in
    /// <c>avatars.json</c> next to the user's teams. The agents state carries shape, color and an image revision only; the images go to
    /// the page on demand (<c>avatarImages</c>), so the state stays small however many roles have one.
    /// </summary>
    internal static class AgentAvatars
    {
        public static readonly string[] Shapes = { "circle", "rounded", "square", "hexagon" };
        /// <summary>The page sends a small square picture (96 px); a data URL longer than this is refused.</summary>
        public const int MaxImageChars = 64 * 1024;
        private const int MaxFileBytes = 64 * 1024 * 1024;
        private static readonly Regex Color = new Regex("^#[0-9a-fA-F]{6}$", RegexOptions.CultureInvariant);
        private static readonly Regex Image = new Regex("^data:image/(png|jpeg|webp);base64,[A-Za-z0-9+/]+={0,2}$", RegexOptions.CultureInvariant);
        private static readonly ConcurrentDictionary<string, object> Locks = new ConcurrentDictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        private static long lastRevision;

        /// <summary>
        /// A revision no picture of this process had before and later than <paramref name="previous"/>. A picture set after "reset to
        /// default" (the entry and its revision are gone) must not get a revision the page already cached an image under: the clock keeps
        /// it ahead of earlier runs, the counter ahead of every revision given in this run.
        /// </summary>
        private static long NextRevision(long previous)
        {
            while (true)
            {
                var last = System.Threading.Interlocked.Read(ref lastRevision);
                var next = Math.Max(Math.Max(previous, last) + 1, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                if (System.Threading.Interlocked.CompareExchange(ref lastRevision, next, last) == last) return next;
            }
        }

        /// <summary>The checked picture to store: <c>{ shape, color?, image? }</c>; anything else is refused.</summary>
        public static JObject Normalize(JObject avatar)
        {
            var shape = Validate(avatar);
            var result = new JObject { ["shape"] = shape };
            if (avatar["color"]?.Type == JTokenType.String) result["color"] = ((string)avatar["color"]!).ToLowerInvariant();
            if (avatar["image"]?.Type == JTokenType.String) result["image"] = (string)avatar["image"]!;
            return result;
        }

        private static string Validate(JObject avatar)
        {
            var shape = (string?)avatar["shape"] ?? "circle";
            if (!Shapes.Contains(shape)) throw new InvalidOperationException(PompLanguage.Pick("모양이 올바르지 않아요.", "The shape is not valid."));
            if (avatar["color"] is JValue color && color.Type == JTokenType.String)
            {
                if (!Color.IsMatch((string)color!)) throw new InvalidOperationException(PompLanguage.Pick("색이 올바르지 않아요.", "The color is not valid."));
            }
            if (avatar["image"] is JValue image && image.Type == JTokenType.String)
            {
                var data = (string)image!;
                if (data.Length > MaxImageChars) throw new InvalidOperationException(PompLanguage.Pick("이미지가 너무 커요.", "The image is too large."));
                if (!Image.IsMatch(data)) throw new InvalidOperationException(PompLanguage.Pick("이미지 형식이 올바르지 않아요.", "The image format is not valid."));
            }
            return shape;
        }

        /// <summary>Only a missing file is empty. Never discard a damaged picture when changing another role.</summary>
        public static JObject Read(string? file)
        {
            if (file == null) return new JObject();
            ProjectData.CheckDirectPath(file);
            return Pictures(StoreJson.Read(file, MaxFileBytes, 8));
        }

        private static JObject Pictures(JObject? data)
        {
            if (data == null) return new JObject();
            if (data["roles"] is not JObject roles) throw new InvalidDataException("Invalid avatar store.");
            foreach (var entry in roles.Properties())
            {
                if (!AgentRoster.IsValidName(entry.Name) || entry.Value is not JObject value
                    || value["shape"]?.Type != JTokenType.String || value["color"]?.Type is not (null or JTokenType.String)
                    || value["image"]?.Type is not (null or JTokenType.String)
                    || value["rev"]?.Type != JTokenType.Integer || (long)value["rev"]! <= 0 || (long)value["rev"]! == long.MaxValue)
                    throw new InvalidDataException("Invalid saved avatar.");
                Validate(value);
            }
            data["roles"] = null;
            return roles;
        }

        /// <summary>
        /// Sets (or with null removes) the picture of <paramref name="name"/>; each change raises its revision. A picture without an
        /// <c>image</c> field keeps the stored image (a shape or color change); <c>image: null</c> removes it.
        /// </summary>
        public static void Write(string file, string name, JObject? avatar)
        {
            lock (Locks.GetOrAdd(Path.GetFullPath(file), _ => new object()))
            {
                var roles = Pictures(LocalStoreJson.Read(file, MaxFileBytes, true, out var hash));
                var rev = (long?)roles[name]?["rev"] ?? 0;
                if (avatar == null)
                {
                    if (!roles.Remove(name)) return;
                }
                else
                {
                    var stored = Normalize(avatar);
                    if (avatar["image"] == null && roles[name]?["image"] is JToken kept) stored["image"] = kept.DeepClone();
                    stored["rev"] = NextRevision(rev);
                    roles[name] = stored;
                }
                var text = new JObject { ["roles"] = roles }.ToString(Formatting.None);
                LocalStoreJson.Write(file, text, MaxFileBytes, hash);
            }
        }

        /// <summary>What the agents state says of a picture: shape, color and, when it has an image, its revision.</summary>
        public static JObject? Summary(JObject? avatar)
        {
            if (avatar == null) return null;
            var summary = new JObject { ["shape"] = avatar["shape"]!.DeepClone() };
            if (avatar["color"] != null) summary["color"] = avatar["color"]!.DeepClone();
            if (avatar["image"] != null) summary["imageRev"] = avatar["rev"]!.DeepClone();
            return summary;
        }
    }
}
