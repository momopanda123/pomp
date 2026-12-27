using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Newtonsoft.Json;

namespace Pomp.Hosting
{
    /// <summary>Language of POMP's own texts (chat window, host messages, editor captions, dialogs). Persisted by the options page.</summary>
    public enum PompUiLanguage
    {
        /// <summary>Follow Visual Studio's display language: English when POMP has no texts in it.</summary>
        Auto = 0,
        Korean = 1,
        English = 2,
        Japanese = 3,
        ChineseSimplified = 4,
        ChineseTraditional = 5,
        German = 6,
        French = 7,
        Spanish = 8,
        Portuguese = 9,
        Italian = 10,
        Russian = 11,
        Polish = 12,
        Czech = 13,
        Turkish = 14,
        Norwegian = 15,
    }

    /// <summary>
    /// The language POMP texts are written in, process-wide. The options page sets <see cref="Choice"/> when its settings are
    /// loaded or applied; everything that shows a text asks <see cref="Pick(string, string)"/> at the moment it builds the text.
    /// Texts already shown keep their language; the chat page follows <see cref="Changed"/> through a new host/hello.
    /// Korean and English are written in the code; the other languages are the embedded Texts\&lt;code&gt;.json files, keyed by the
    /// English text (docs/architecture.md "언어"). A text without a translation is shown in English.
    /// </summary>
    public static class PompLanguage
    {
        /// <summary>One language: its option value, file code, culture, name in itself and in English, and the code speech recognition uses.</summary>
        public sealed class Info
        {
            internal Info(PompUiLanguage choice, string code, string locale, string nativeName, string englishName, string speechCode)
            {
                Choice = choice;
                Code = code;
                Locale = locale;
                NativeName = nativeName;
                EnglishName = englishName;
                SpeechCode = speechCode;
            }

            public PompUiLanguage Choice { get; }
            public string Code { get; }
            public string Locale { get; }
            public string NativeName { get; }
            public string EnglishName { get; }
            public string SpeechCode { get; }
        }

        private static readonly Info English = new Info(PompUiLanguage.English, "en", "en-US", "English", "English", "en");

        /// <summary>Every language POMP is available in, in the order the options page lists them.</summary>
        public static IReadOnlyList<Info> All { get; } = new[]
        {
            new Info(PompUiLanguage.Korean, "ko", "ko-KR", "한국어", "Korean", "ko"),
            English,
            new Info(PompUiLanguage.Japanese, "ja", "ja-JP", "日本語", "Japanese", "ja"),
            new Info(PompUiLanguage.ChineseSimplified, "zh-Hans", "zh-CN", "简体中文", "Simplified Chinese", "zh"),
            new Info(PompUiLanguage.ChineseTraditional, "zh-Hant", "zh-TW", "繁體中文", "Traditional Chinese", "zh"),
            new Info(PompUiLanguage.German, "de", "de-DE", "Deutsch", "German", "de"),
            new Info(PompUiLanguage.French, "fr", "fr-FR", "Français", "French", "fr"),
            new Info(PompUiLanguage.Spanish, "es", "es-ES", "Español", "Spanish", "es"),
            new Info(PompUiLanguage.Portuguese, "pt-BR", "pt-BR", "Português (Brasil)", "Brazilian Portuguese", "pt"),
            new Info(PompUiLanguage.Italian, "it", "it-IT", "Italiano", "Italian", "it"),
            new Info(PompUiLanguage.Russian, "ru", "ru-RU", "Русский", "Russian", "ru"),
            new Info(PompUiLanguage.Polish, "pl", "pl-PL", "Polski", "Polish", "pl"),
            new Info(PompUiLanguage.Czech, "cs", "cs-CZ", "Čeština", "Czech", "cs"),
            new Info(PompUiLanguage.Turkish, "tr", "tr-TR", "Türkçe", "Turkish", "tr"),
            new Info(PompUiLanguage.Norwegian, "nb", "nb-NO", "Norsk bokmål", "Norwegian Bokmål", "no"),
        };

        private static readonly ConcurrentDictionary<string, Lazy<IReadOnlyDictionary<string, string>>> Tables =
            new ConcurrentDictionary<string, Lazy<IReadOnlyDictionary<string, string>>>(StringComparer.Ordinal);

        private static int choice; // PompUiLanguage

        /// <summary>Raised (on the thread that changed <see cref="Choice"/>) when the effective language changed.</summary>
        public static event EventHandler? Changed;

        public static PompUiLanguage Choice
        {
            get => (PompUiLanguage)Volatile.Read(ref choice);
            set
            {
                if (!Enum.IsDefined(typeof(PompUiLanguage), value))
                {
                    value = PompUiLanguage.Auto;
                }

                var before = Locale;
                Interlocked.Exchange(ref choice, (int)value);
                if (!string.Equals(before, Locale, StringComparison.Ordinal))
                {
                    Changed?.Invoke(null, EventArgs.Empty);
                }
            }
        }

        /// <summary>The language in effect: the choice, else the one matching VS's UI culture, else English.</summary>
        public static Info Current
        {
            get
            {
                var chosen = Choice;
                return chosen == PompUiLanguage.Auto ? ForCulture(CultureInfo.CurrentUICulture) : All.First(info => info.Choice == chosen);
            }
        }

        /// <summary>True when POMP texts are Korean.</summary>
        public static bool IsKorean => Current.Choice == PompUiLanguage.Korean;

        /// <summary>The locale sent to the chat page (host/hello): a fixed tag for an explicit choice, else VS's UI culture.</summary>
        public static string Locale => Choice == PompUiLanguage.Auto ? CultureInfo.CurrentUICulture.Name : Current.Locale;

        /// <summary>The POMP language of a culture; English when there is none.</summary>
        public static Info ForCulture(CultureInfo culture)
        {
            var code = culture.TwoLetterISOLanguageName;
            if (code == "zh")
            {
                var name = culture.Name;
                var traditional = name.IndexOf("Hant", StringComparison.OrdinalIgnoreCase) >= 0 || name.StartsWith("zh-TW", StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith("zh-HK", StringComparison.OrdinalIgnoreCase) || name.StartsWith("zh-MO", StringComparison.OrdinalIgnoreCase) || name.Equals("zh-CHT", StringComparison.OrdinalIgnoreCase);
                code = traditional ? "zh-Hant" : "zh-Hans";
            }
            else if (code == "pt") code = "pt-BR";
            else if (code == "no" || code == "nn") code = "nb";
            return All.FirstOrDefault(info => info.Code == code) ?? English;
        }

        /// <summary>The text in the language in effect.</summary>
        public static string Pick(string korean, string english)
        {
            var language = Current;
            return language.Choice == PompUiLanguage.Korean ? korean : Translate(english, language);
        }

        /// <summary>The text in the language in effect, with <c>{0}</c>-style places filled in.</summary>
        public static string Pick(string korean, string english, params object?[] values) =>
            string.Format(CultureInfo.CurrentCulture, Pick(korean, english), values);

        /// <summary>An English text in the language in effect; the text itself for Korean, English and a text without a translation.</summary>
        public static string Translate(string english) => Translate(english, Current);

        /// <summary>True when <paramref name="text"/> is this label as POMP shows it now, or as it shows it in Korean or English.</summary>
        public static bool IsLabel(string text, string korean, string english) =>
            text == korean || string.Equals(text, english, StringComparison.OrdinalIgnoreCase) || text == Pick(korean, english);

        /// <summary>The translations of one language, English text first; empty for Korean and English.</summary>
        public static IReadOnlyDictionary<string, string> Table(string code) =>
            Tables.GetOrAdd(code, key => new Lazy<IReadOnlyDictionary<string, string>>(() => Load(key))).Value;

        private static string Translate(string english, Info language) =>
            language.Choice != PompUiLanguage.Korean && language.Choice != PompUiLanguage.English && Table(language.Code).TryGetValue(english, out var text)
                ? text
                : english;

        private static IReadOnlyDictionary<string, string> Load(string code)
        {
            using var stream = typeof(PompLanguage).Assembly.GetManifestResourceStream("Pomp.Texts." + code);
            if (stream == null) return new Dictionary<string, string>();
            using var reader = new JsonTextReader(new StreamReader(stream, Encoding.UTF8));
            return JsonSerializer.CreateDefault().Deserialize<Dictionary<string, string>>(reader) ?? new Dictionary<string, string>();
        }
    }
}
