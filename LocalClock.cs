using System;
using System.Globalization;

namespace TiboResetWatch;

// Keep instants in UTC. Resolve the Windows zone again whenever the UI refreshes.
internal readonly record struct LocalClock(TimeZoneInfo Zone)
{
    private static readonly CultureInfo Chinese = CultureInfo.GetCultureInfo("zh-CN");
    internal static LocalClock Current => new(TimeZoneInfo.Local);
    internal string Name => Zone.Id is "China Standard Time" or "Asia/Shanghai" ? "北京时间" : "本地时间";
    internal DateTimeOffset At(DateTimeOffset time) => TimeZoneInfo.ConvertTime(time, Zone);
    internal DateOnly Day(DateTimeOffset time) => DateOnly.FromDateTime(At(time).DateTime);
    internal string Offset(DateTimeOffset time) => "UTC" + At(time).ToString("zzz", CultureInfo.InvariantCulture);
    internal string Stamp(DateTimeOffset time) => At(time).ToString("M 月 d 日（ddd）HH:mm", Chinese);
    internal string Short(DateTimeOffset time) => At(time).ToString("MM/dd HH:mm", CultureInfo.InvariantCulture);
    internal string Checked(DateTimeOffset time) => At(time).ToString("MM/dd HH:mm:ss", CultureInfo.InvariantCulture);
    internal string OffsetIfDifferent(DateTimeOffset time, DateTimeOffset reference) =>
        At(time).Offset == At(reference).Offset ? "" : $" ({Offset(time)})";
}

// A date-only post has no scheduled instant. Use the author's calendar for
// "tomorrow", then convert both midnights separately (a day may be 23 or 25 h).
internal sealed record PacificDay(DateTimeOffset Start, DateTimeOffset End)
{
    internal static PacificDay? Tomorrow(DateTimeOffset posted)
    {
        if (!TimeZoneInfo.TryFindSystemTimeZoneById("Pacific Standard Time", out var pacific)) return null;
        var day = TimeZoneInfo.ConvertTime(posted, pacific).Date.AddDays(1);
        return new(TimeZoneInfo.ConvertTimeToUtc(day, pacific), TimeZoneInfo.ConvertTimeToUtc(day.AddDays(1), pacific));
    }

    internal string Display(LocalClock clock, DateTimeOffset now)
    {
        if (clock.Day(Start) == clock.Day(End.AddTicks(-1)))
            return clock.At(Start).ToString("M 月 d 日（ddd）", CultureInfo.GetCultureInfo("zh-CN")) + "，具体时间未定";
        return $"{clock.Short(Start)}{clock.OffsetIfDifferent(Start, now)} 至 {clock.Short(End)}{clock.OffsetIfDifferent(End, now)}";
    }
}
