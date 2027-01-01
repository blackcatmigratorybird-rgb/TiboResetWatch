using System;
using System.Globalization;
using System.Text.RegularExpressions;

namespace TiboResetWatch;

// Parse only the statement about the reset. No local machine date enters the
// calculation. The viewer's time zone is applied later, when drawing the card.
internal sealed record PostTime(DateTimeOffset? Target = null, ResetDay? Day = null,
    bool Deadline = false, bool Approximate = false, bool AssumedPacific = false)
{
    private const string CalendarDate = @"(?:jan(?:uary)?|feb(?:ruary)?|mar(?:ch)?|apr(?:il)?|may|june?|july?|aug(?:ust)?|sept?(?:ember)?|oct(?:ober)?|nov(?:ember)?|dec(?:ember)?)\s+[0-9]{1,2}(?:st|nd|rd|th)?(?:,?\s+20[0-9]{2})?";
    private const string DayPattern = @"\b(?:day after tomorrow|tomorrow|today|tonight|next day|(?:next )?(?:monday|tuesday|wednesday|thursday|friday|saturday|sunday)|" + CalendarDate + @")\b";
    private const string ZonePattern = @"\b(?:pst|pdt|pt|pacific(?: time)?|utc|gmt|est|edt|et|eastern(?: time)?)\b";
    private const string ClockPattern = @"\b(?:(?<word>noon|midnight)|(?<hour>[0-9]{1,2})(?::(?<minute>[0-5][0-9])\s*(?<ampm>[ap]\.?m)?|\s*(?<ampm>[ap]\.?m)|(?=\s*(?:pst|pdt|pt|utc|gmt|est|edt|et)\b)))\b";
    private const string IntervalPattern = @"\bin\s+([0-9]{1,3})\s*(hours?|hrs?|h|minutes?|mins?|m)\b";
    private const string Past = @"\b(?:done|completed?|finished|landed|live|was|were|already|ago|just reset|have reset|we.ve reset|rolled out|rolling out|propagated)\b";
    private static readonly string[] Week = ["周日", "周一", "周二", "周三", "周四", "周五", "周六"];

    private static string[] Clauses(string words) =>
        Regex.Split(Regex.Replace(words, @"https?://\S+", "").Trim(), @"(?<=[.!?])\s+|[\r\n;]+|(?:,\s*|\s+and\s+)(?=(?:and |but )?(?:next|another|second|we.ll|we will)\b)");

    private static bool IsTimeReply(string part)
    {
        string rest = Regex.Replace(part, DayPattern + "|" + ClockPattern + "|" + ZonePattern + "|" + IntervalPattern, "");
        return !Regex.IsMatch(Regex.Replace(rest, @"\b(?:yes|by|before|at|on|around|morning|afternoon|evening|night)\b", ""), @"[\p{L}\d]");
    }

    // A post can confirm the previous round and preview another in a later clause.
    internal static string? Preview(string words, bool scheduled)
    {
        var parts = Clauses(words);
        foreach (var part in parts)
        {
            if (!Regex.IsMatch(part, DayPattern) && !Regex.IsMatch(part, ClockPattern) && !Regex.IsMatch(part, IntervalPattern)) continue;
            if (Regex.IsMatch(part, @"\b(?:no(?! later than)|not|never|won.t|can.t|isn.t|maybe|might|rumou?r|unlikely|if|yesterday|instead of|cancelled|canceled)\b") ||
                part.TrimEnd().EndsWith('?')) continue;
            if (Regex.IsMatch(part, Past) && !Regex.IsMatch(part, @"\b(?:will be|going to be|will start)\b")) continue;
            // Some linked replies contain just "Tomorrow" or "5pm PST".
            if (scheduled || Regex.IsMatch(part, @"\b(?:resets?|resetting|next one|another one|next round)\b") ||
                (parts.Length == 1 && IsTimeReply(part)))
                return part;
        }
        return null;
    }

    internal static PostTime? Completed(string words, DateTimeOffset posted)
    {
        foreach (var part in Clauses(words))
        {
            if (!Regex.IsMatch(part, Past) || !Regex.IsMatch(part, ClockPattern) ||
                !Regex.IsMatch(part, @"\breset\b") || Regex.IsMatch(part, @"\b(?:next|another|tomorrow|yesterday|not|will|by|before|scheduled|expected)\b")) continue;
            var time = Read(part, posted);
            if (time.Target <= posted && time.Target >= posted.AddDays(-1)) return time;
        }
        return null;
    }

    internal static PostTime Read(string words, DateTimeOffset? published, DateTimeOffset? scheduled = null)
    {
        words = words.ToLowerInvariant();
        bool deadline = Regex.IsMatch(words, @"\b(?:by|before|no later than|at the latest)\b");
        bool approximate = Regex.IsMatch(words, @"\b(?:around|about|roughly|approximately|aiming|targeting|hopefully|expect(?:ed)?|probably|should)\b");
        var interval = Regex.Match(words, IntervalPattern);
        if (interval.Success && published != null)
        {
            int amount = int.Parse(interval.Groups[1].Value, CultureInfo.InvariantCulture);
            var delta = interval.Groups[2].Value.StartsWith('h') ? TimeSpan.FromHours(amount) : TimeSpan.FromMinutes(amount);
            return new(published + delta, Deadline: deadline, Approximate: true);
        }
        var clocks = Regex.Matches(words, ClockPattern);
        var days = Regex.Matches(words, DayPattern);
        var zones = Regex.Matches(words, ZonePattern);
        if (clocks.Count > 1 || days.Count > 1 || zones.Count > 1) return new();
        // A tracker's scheduled_for can be the end of a date-only promise.
        // Accept a precise timestamp only if the post actually supplies a clock.
        if (clocks.Count == 1 && scheduled != null)
            return new(scheduled, Deadline: deadline, Approximate: approximate || zones.Count == 0);
        if (published == null || (days.Count == 0 && clocks.Count == 0)) return new();
        string zoneText = zones.Count == 0 ? "" : zones[0].Value;
        if ((zoneText == "" && Regex.IsMatch(words, @"\b(?:bst|cet|cest|cst|cdt|ist|jst|kst|aest|mst|mdt)\b")) ||
            Regex.IsMatch(words, @"\b(?:utc|gmt)\s*[+-]\s*\d")) return new();
        var zoneId = zoneText switch {
            "utc" or "gmt" => "UTC",
            "est" or "edt" or "et" or "eastern" or "eastern time" => "Eastern Standard Time",
            _ => "Pacific Standard Time"
        };
        if (!TimeZoneInfo.TryFindSystemTimeZoneById(zoneId, out var zone)) return new();
        // Use the stated fixed offset for an explicit abbreviation on a clock.
        if (clocks.Count == 1 && zoneText is "pst" or "pdt" or "est" or "edt")
        {
            var offset = zoneText switch { "pst" => -8, "pdt" => -7, "est" => -5, _ => -4 };
            zone = TimeZoneInfo.CreateCustomTimeZone(zoneText, TimeSpan.FromHours(offset), zoneText, zoneText);
        }
        var day = TimeZoneInfo.ConvertTime(published.Value, zone).Date;
        string token = days.Count > 0 ? days[0].Value : "";
        string label;
        switch (token)
        {
            case "tomorrow": case "next day": day = day.AddDays(1); label = "明天"; break;
            case "day after tomorrow": day = day.AddDays(2); label = "后天"; break;
            case "tonight": label = "今晚"; break;
            case "today": label = "今天"; break;
            case "": label = ""; break;
            case var date when Regex.IsMatch(date, CalendarDate):
                var cleaned = Regex.Replace(date.Replace(",", ""), @"(?<=\d)(?:st|nd|rd|th)\b", "");
                bool hasYear = Regex.IsMatch(cleaned, @"\b20\d\d$");
                if (!hasYear) cleaned += " " + day.Year.ToString(CultureInfo.InvariantCulture);
                if (!DateTime.TryParseExact(cleaned, ["MMM d yyyy", "MMMM d yyyy"], CultureInfo.InvariantCulture,
                    DateTimeStyles.AllowWhiteSpaces, out var parsed)) return new();
                if (!hasYear && parsed < day) parsed = parsed.AddYears(1);
                if (parsed > day.AddDays(90)) return new();
                day = parsed;
                label = $"{day.Month} 月 {day.Day} 日";
                break;
            default:
                if (!Enum.TryParse<DayOfWeek>(token.Replace("next ", ""), true, out var weekday)) return new();
                int ahead = ((int)weekday - (int)day.DayOfWeek + 7) % 7;
                day = day.AddDays(ahead == 0 && token.StartsWith("next ") ? 7 : ahead);
                label = Week[(int)weekday];
                break;
        }
        if (clocks.Count == 0)
        {
            label += Regex.Match(words, @"\b(?:morning|afternoon|evening|night)\b").Value switch
            {
                "morning" => "上午", "afternoon" => "下午", "evening" or "night" => "晚上", _ => ""
            };
            var zoneName = zoneId switch { "UTC" => "UTC", "Eastern Standard Time" => "美国东部时间", _ => "美国太平洋时间" };
            return new(Day: new(TimeZoneInfo.ConvertTimeToUtc(day, zone), TimeZoneInfo.ConvertTimeToUtc(day.AddDays(1), zone), label, zoneName),
                Deadline: deadline);
        }
        // Do not guess the date when a post gives an unsupported calendar date.
        if (Regex.IsMatch(words, @"\d+[/\-]\d+")) return new();
        var time = clocks[0].Groups;
        int hour = time["word"].Value == "noon" ? 12 : 0;
        if (time["hour"].Success) hour = int.Parse(time["hour"].Value, CultureInfo.InvariantCulture);
        var minute = time["minute"].Success ? int.Parse(time["minute"].Value, CultureInfo.InvariantCulture) : 0;
        if (time["ampm"].Success)
        {
            if (hour is < 1 or > 12) return new();
            hour = hour % 12 + (time["ampm"].Value[0] == 'p' ? 12 : 0);
        }
        if (hour > 23) return new();
        var local = day.AddHours(hour).AddMinutes(minute);
        if (zone.IsInvalidTime(local) || zone.IsAmbiguousTime(local)) return new();
        var target = new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(local, zone));
        return new(target, Deadline: deadline, Approximate: approximate, AssumedPacific: zoneText == "");
    }
}
