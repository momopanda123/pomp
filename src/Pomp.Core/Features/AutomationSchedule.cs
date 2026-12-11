using System;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using Pomp.Hosting;

namespace Pomp.Features
{
    /// <summary>
    /// When a schedule rule runs: a 5-field cron expression in local time (<c>m h dom mon dow</c>; <c>*</c>, <c>*/n</c>, <c>a</c>, <c>a-b</c>,
    /// <c>a-b/n</c> and comma lists; day of week 0–7 with 0 and 7 Sunday; when both day fields are restricted, either one matches), or a
    /// one-shot <c>once YYYY-MM-DDTHH:MM</c> in local time. Local times that do not exist (a clock change) are skipped; a repeated local time
    /// runs at its first occurrence.
    /// </summary>
    internal sealed class AutomationSchedule
    {
        internal const int MaxChars = 120;
        /// <summary>How far ahead a run is looked for; a cron that matches no real date (Feb 30) has none.</summary>
        private const int HorizonYears = 5;
        private static readonly Regex Once = new Regex(@"\Aonce (\d{4}-\d{2}-\d{2}T\d{2}:\d{2})\z", RegexOptions.CultureInvariant);

        private readonly bool[] minutes = new bool[60], hours = new bool[24], days = new bool[32], months = new bool[13], weekdays = new bool[7];
        private readonly bool dayRestricted, weekdayRestricted;
        private readonly DateTime? once;
        private readonly TimeZoneInfo zone;

        /// <summary>The normalized text (single spaces), as it is stored.</summary>
        internal string Text { get; }

        private AutomationSchedule(string text, DateTime once, TimeZoneInfo zone) { Text = text; this.once = once; this.zone = zone; }

        private AutomationSchedule(string text, string[] fields, TimeZoneInfo zone)
        {
            Text = text; this.zone = zone;
            Fill(minutes, fields[0], 0, 59, out _);
            Fill(hours, fields[1], 0, 23, out _);
            Fill(days, fields[2], 1, 31, out dayRestricted);
            Fill(months, fields[3], 1, 12, out _);
            var week = new bool[8];
            Fill(week, fields[4], 0, 7, out weekdayRestricted);
            for (var day = 0; day < 7; day++) weekdays[day] = week[day] || (day == 0 && week[7]);
        }

        /// <summary>The schedule, or an <see cref="ArgumentException"/> that says the text is invalid.</summary>
        internal static AutomationSchedule Parse(string? text, TimeZoneInfo? zone = null)
        {
            zone ??= TimeZoneInfo.Local;
            var value = string.Join(" ", (text ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            try
            {
                if (value.Length == 0 || value.Length > MaxChars) throw new FormatException();
                var once = Once.Match(value);
                if (once.Success)
                    return new AutomationSchedule(value, DateTime.ParseExact(once.Groups[1].Value, "yyyy-MM-dd'T'HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None), zone);
                var fields = value.Split(' ');
                if (fields.Length != 5) throw new FormatException();
                return new AutomationSchedule(value, fields, zone);
            }
            catch (Exception ex) when (ex is FormatException || ex is OverflowException || ex is ArgumentOutOfRangeException)
            {
                throw new ArgumentException(PompLanguage.Pick("일정 형식이 올바르지 않아요.", "The schedule is invalid."), ex);
            }
        }

        private static void Fill(bool[] slots, string field, int min, int max, out bool restricted)
        {
            // As cron reads it: a day field that starts with "*" leaves the other day field alone.
            restricted = !field.StartsWith("*", StringComparison.Ordinal);
            foreach (var part in field.Split(','))
            {
                var range = part; var step = 1;
                var slash = part.IndexOf('/');
                if (slash >= 0)
                {
                    range = part.Substring(0, slash);
                    step = Number(part.Substring(slash + 1), 1, max - min + 1);
                }
                int from, to;
                if (range == "*") { from = min; to = max; }
                else
                {
                    var dash = range.IndexOf('-');
                    // A step needs a range ("5-59/15"): "5/15" is not cron everywhere, and the page refuses it too.
                    if (dash < 0 && slash >= 0) throw new FormatException();
                    from = Number(dash < 0 ? range : range.Substring(0, dash), min, max);
                    to = dash < 0 ? from : Number(range.Substring(dash + 1), min, max);
                    if (to < from) throw new FormatException();
                }
                for (var value = from; value <= to; value += step) slots[value] = true;
            }
        }

        private static int Number(string text, int min, int max)
        {
            if (text.Length == 0 || text.Length > 2 || !text.All(c => c >= '0' && c <= '9')) throw new FormatException();
            var value = int.Parse(text, CultureInfo.InvariantCulture);
            if (value < min || value > max) throw new FormatException();
            return value;
        }

        private bool DayMatches(DateTime local)
        {
            var day = days[local.Day]; var weekday = weekdays[(int)local.DayOfWeek];
            return dayRestricted && weekdayRestricted ? day || weekday : day && weekday;
        }

        /// <summary>The instant of a local minute; null when that minute does not exist here (the clock skipped it).</summary>
        private DateTimeOffset? Instant(DateTime local)
        {
            if (zone.IsInvalidTime(local)) return null;
            // A repeated local time (the clock went back) runs at its first occurrence: the larger offset.
            var offset = zone.IsAmbiguousTime(local) ? zone.GetAmbiguousTimeOffsets(local).Max() : zone.GetUtcOffset(local);
            return new DateTimeOffset(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), offset);
        }

        private DateTime Local(DateTimeOffset instant)
        {
            var local = TimeZoneInfo.ConvertTime(instant, zone).DateTime;
            return new DateTime(local.Year, local.Month, local.Day, local.Hour, local.Minute, 0, DateTimeKind.Unspecified);
        }

        /// <summary>The first run strictly after <paramref name="after"/>; null when there is none (a past one-shot, a date that never comes).</summary>
        internal DateTimeOffset? Next(DateTimeOffset after)
        {
            if (once is DateTime single) return Instant(single) is DateTimeOffset at && at > after ? at : (DateTimeOffset?)null;
            var local = Local(after).AddMinutes(1);
            var end = local.AddYears(HorizonYears);
            while (local < end)
            {
                if (!months[local.Month]) { local = new DateTime(local.Year, local.Month, 1).AddMonths(1); continue; }
                if (!DayMatches(local)) { local = local.Date.AddDays(1); continue; }
                if (!hours[local.Hour]) { local = local.Date.AddHours(local.Hour + 1); continue; }
                if (!minutes[local.Minute]) { local = local.AddMinutes(1); continue; }
                if (Instant(local) is DateTimeOffset at && at > after) return at;
                local = local.AddMinutes(1);
            }
            return null;
        }

        /// <summary>The last run in (<paramref name="after"/>, <paramref name="atOrBefore"/>]; null when none falls in it.</summary>
        internal DateTimeOffset? Latest(DateTimeOffset after, DateTimeOffset atOrBefore)
        {
            if (atOrBefore <= after) return null;
            if (once is DateTime single) return Instant(single) is DateTimeOffset at && at > after && at <= atOrBefore ? at : (DateTimeOffset?)null;
            var local = Local(atOrBefore);
            // One day of slack covers a clock change between the two ends; the instant check below is exact.
            var floor = Local(after).AddDays(-1);
            while (local > floor)
            {
                if (!months[local.Month]) { local = new DateTime(local.Year, local.Month, 1).AddMinutes(-1); continue; }
                if (!DayMatches(local)) { local = local.Date.AddMinutes(-1); continue; }
                if (!hours[local.Hour]) { local = local.Date.AddHours(local.Hour).AddMinutes(-1); continue; }
                if (!minutes[local.Minute]) { local = local.AddMinutes(-1); continue; }
                if (Instant(local) is DateTimeOffset at && at <= atOrBefore)
                {
                    if (at <= after) return null;
                    return at;
                }
                local = local.AddMinutes(-1);
            }
            return null;
        }

        /// <summary>How many runs fall in (<paramref name="after"/>, <paramref name="before"/>), counting at most <paramref name="cap"/>.</summary>
        internal int CountBetween(DateTimeOffset after, DateTimeOffset before, int cap)
        {
            var count = 0;
            for (var next = Next(after); next is DateTimeOffset at && at < before && count < cap; next = Next(at)) count++;
            return count;
        }
    }
}
