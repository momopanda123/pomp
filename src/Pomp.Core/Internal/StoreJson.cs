using System.IO;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Pomp.Internal
{
    /// <summary>Reads one UTF-8 object. Only an absent file is an empty store; a failed read must not permit replacement.</summary>
    internal static class StoreJson
    {
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(true, true);
        private static readonly JsonLoadSettings Settings = new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error };

        internal static JObject? Read(string path, long maxBytes, int depth, FileShare share = FileShare.ReadWrite | FileShare.Delete)
        {
            FileStream stream;
            try { stream = new FileStream(path, FileMode.Open, FileAccess.Read, share); }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
            using (stream)
            {
                if (stream.Length > maxBytes) throw new InvalidDataException("The file is too large.");
                using var text = new StreamReader(stream, Utf8, detectEncodingFromByteOrderMarks: false);
                try { return Parse(text, depth); }
                catch (DecoderFallbackException ex) { throw new InvalidDataException("Invalid UTF-8.", ex); }
            }
        }

        internal static JObject Parse(TextReader text, int depth)
        {
            using var reader = new JsonTextReader(text) { MaxDepth = depth, DateParseHandling = DateParseHandling.None };
            var data = JObject.Load(reader, Settings);
            if (reader.Read()) throw new InvalidDataException("Trailing content.");
            return data;
        }
    }
}
