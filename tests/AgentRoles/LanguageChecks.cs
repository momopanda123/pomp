using System;
using System.Globalization;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using Pomp.Features;
using Pomp.Hosting;

/// <summary>The languages of the host's texts: which one a culture gets, and that every translation can be shown.</summary>
internal static class LanguageChecks
{
    public static void Verify()
    {
        var before = PompLanguage.Choice;
        try
        {
            foreach (var (culture, code) in new[]
            {
                ("ko-KR", "ko"), ("en-GB", "en"), ("ja-JP", "ja"), ("zh-CN", "zh-Hans"), ("zh-SG", "zh-Hans"), ("zh-TW", "zh-Hant"), ("zh-HK", "zh-Hant"),
                ("zh-Hant", "zh-Hant"), ("pt-PT", "pt-BR"), ("nb-NO", "nb"), ("nn-NO", "nb"), ("fr-CA", "fr"), ("tr-TR", "tr"), ("fi-FI", "en"),
            })
                Check(PompLanguage.ForCulture(CultureInfo.GetCultureInfo(culture)).Code == code, culture + " should show " + code + ".");
            Check(PompLanguage.ForCulture(CultureInfo.InvariantCulture).Code == "en", "The invariant culture should show English.");
            Check(Enum.GetValues(typeof(PompUiLanguage)).Cast<PompUiLanguage>().Count() == PompLanguage.All.Count + 1, "A language choice has no language.");

            // More values than any text has places: a place that is not a number, or a stray brace, throws.
            var values = Enumerable.Range(0, 12).Select(i => (object)("<" + i + ">")).ToArray();
            foreach (var info in PompLanguage.All)
            {
                PompLanguage.Choice = info.Choice;
                Check(PompLanguage.Pick("한국어 원문", "No such text") == (info.Code == "ko" ? "한국어 원문" : "No such text"), info.Code + " should fall back to English.");
                var table = PompLanguage.Table(info.Code);
                if (info.Code is "ko" or "en") { Check(table.Count == 0, info.Code + " is written in the code."); continue; }
                Check(table.Count > 1500, info.Code + " has only " + table.Count + " texts.");
                foreach (var pair in table.Where(pair => pair.Key.Contains("{0}")))
                {
                    try { string.Format(CultureInfo.InvariantCulture, pair.Value, values); }
                    catch (FormatException) { throw new InvalidOperationException(info.Code + " cannot show: " + pair.Value); }
                }
                Check(PompLanguage.Pick("모델", "Model") == table["Model"], info.Code + " does not use its own texts.");
                Check(PompLanguage.IsLabel(table["Automatic"], "자동", "Automatic") && PompLanguage.IsLabel("자동", "자동", "Automatic") && !PompLanguage.IsLabel("?", "자동", "Automatic"),
                    info.Code + " does not recognise its own option label.");
                Check(PompLanguage.Pick("응답 {0}", "Could not reach {0}.", "Slack").Contains("Slack"), info.Code + " lost a value.");
            }

            VerifyDefaultTeam();

            var changes = 0;
            void Count(object? sender, EventArgs e) => changes++;
            PompLanguage.Choice = PompUiLanguage.Japanese;
            PompLanguage.Changed += Count;
            try { PompLanguage.Choice = PompUiLanguage.Japanese; PompLanguage.Choice = PompUiLanguage.Norwegian; }
            finally { PompLanguage.Changed -= Count; }
            Check(changes == 1 && PompLanguage.Locale == "nb-NO", "A language change should be told once.");
            Check(Dictation.EngineLanguage(new DictationOptions(DictationModel.Balanced, null)) == "no", "Voice input should follow the POMP language.");
        }
        finally { PompLanguage.Choice = before; }
        Console.WriteLine("PASS: languages, cultures, translated texts and their values.");
    }

    /// <summary>The shipped team is shown in the language in effect until the user rewords it, whatever else is edited.</summary>
    private static void VerifyDefaultTeam()
    {
        var home = Path.Combine(Path.GetTempPath(), "pomp-team-" + Guid.NewGuid().ToString("N").Substring(0, 8));
        try
        {
            var teams = Directory.CreateDirectory(Path.Combine(home, "teams")).FullName;
            File.Copy(Path.Combine("src", "Pomp.OmpExtension", "teams", "code-delivery.json"), Path.Combine(teams, "code-delivery.json"));
            var roster = new AgentRoster(null, home, teams);
            AgentTeam Shown(PompUiLanguage language) { PompLanguage.Choice = language; return roster.ListTeams().Single(team => team.Id == "code-delivery"); }
            AgentTeam Save(AgentTeam team, string title, string instructions) => roster.SaveTeam("user", new JObject
            {
                ["id"] = team.Id, ["title"] = title, ["goal"] = team.Goal, ["members"] = new JArray(team.Members), ["mode"] = team.Mode, ["instructions"] = instructions
            }, team.Hash);

            Check(Shown(PompUiLanguage.Korean).Title == "개발·리뷰 팀" && Shown(PompUiLanguage.English).Title == "Development & Review Team", "The shipped team's file no longer holds the title the code knows.");
            foreach (var info in PompLanguage.All.Where(info => info.Code != "ko"))
            {
                var team = Shown(info.Choice);
                Check(!(team.Title + team.Goal).Any(c => c >= '가' && c <= '힣') && team.Title.Length <= 40, info.Code + " shows the shipped team as: " + team.Title);
            }

            // Importing the shipped team over itself changes nothing, whatever language POMP or the template's texts are in.
            var templates = new TeamTemplate(roster);
            var shipped = JObject.Parse(File.ReadAllText(Path.Combine(teams, "code-delivery.json")));
            string? Status(PompUiLanguage language, string title, string goal)
            {
                PompLanguage.Choice = language;
                var team = (JObject)shipped.DeepClone();
                team["title"] = title;
                team["goal"] = goal;
                var template = new JObject { ["format"] = "pomp-team-template", ["version"] = 1, ["team"] = team, ["roles"] = new JArray() };
                return (string?)templates.Preview(template.ToString(), "user")["team"]!["status"];
            }
            var (koreanTitle, koreanGoal) = ((string)shipped["title"]!, (string)shipped["goal"]!);
            var english = Shown(PompUiLanguage.English);
            foreach (var info in PompLanguage.All)
            {
                Check(Status(info.Choice, koreanTitle, koreanGoal) == "same", info.Code + " reports the shipped team's Korean template as a conflict.");
                Check(Status(info.Choice, english.Title, english.Goal) == "same", info.Code + " reports the shipped team's English template as a conflict.");
                Check(Status(info.Choice, "My team", koreanGoal) == "conflict" && Status(info.Choice, koreanTitle, "My goal") == "conflict",
                    info.Code + " takes a reworded template for the shipped team.");
            }

            var german = Shown(PompUiLanguage.German);
            Check(Save(german, german.Title, "Edited").Title == german.Title, "An edit changed the shown title.");
            var french = Shown(PompUiLanguage.French);
            Check(french.Title != german.Title && french.Goal != german.Goal && french.Instructions == "Edited", "An edited shipped team stopped following the language.");
            Save(french, "My team", "Edited");
            Check(Shown(PompUiLanguage.Japanese).Title == "My team", "A title the user chose was replaced.");
        }
        finally { if (Directory.Exists(home)) Directory.Delete(home, true); }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
